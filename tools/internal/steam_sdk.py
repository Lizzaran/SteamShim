"""Steamworks SDK header discovery and vtable layout extraction.

The parser is shared by the ABI history evidence and the automatic catalog
import. It deliberately does not know about handlers or generated C#.
"""

import ast
import hashlib
import json
import re
from pathlib import Path

import steam_abi


# The evidence targets Steamworks' Windows x64 MSVC ABI. Headers use
# platform guards for PS3/POSIX/server declarations, and callback structs
# select their packing from the platform. Supplying the target's predefined
# macros keeps those branches out of the Windows method/layout evidence.
DEFAULT_MACROS = {
    "_WIN32": "1",
    "_WIN64": "1",
    "_MSC_VER": "1930",
    "_M_X64": "100",
    "_M_AMD64": "100",
    "__cplusplus": "199711",
    "VALVE_CALLBACK_PACK_LARGE": "1",
    # steamnetworkingtypes.h selects the SDR API in these SDK versions; each
    # header is parsed independently, so supply the same build configuration.
    "STEAMNETWORKINGSOCKETS_ENABLE_SDR": "1",
}


def discover_headers(directory):
    """Return the sorted unique names of every isteam*.h file under a directory."""
    directory = Path(directory)
    if not directory.is_dir():
        return []
    return sorted(
        {
            path.name
            for path in directory.rglob("isteam*.h")
            if path.is_file()
        }
    )


def header_digest(data):
    """Hash a header the same way parse_headers reports its content."""
    if isinstance(data, str):
        text = data
    else:
        text = bytes(data).decode("utf-8-sig", errors="replace")
    text = text.replace("\r\n", "\n").replace("\r", "\n")
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def clean_whitespace(text):
    return re.sub(r"\s+", " ", text).strip()


def strip_comments(text):
    out = []
    i = 0
    state = "code"
    length = len(text)
    while i < length:
        ch = text[i]
        following = text[i : i + 2]
        if state == "code":
            if following == "//":
                state = "line"
                i += 2
                continue
            if following == "/*":
                state = "block"
                i += 2
                continue
            if ch == '"':
                state = "string"
            elif ch == "'":
                state = "char"
            out.append(ch)
            i += 1
        elif state == "line":
            if ch == "\n":
                state = "code"
                out.append(ch)
            i += 1
        elif state == "block":
            if following == "*/":
                state = "code"
                i += 2
            else:
                if ch == "\n":
                    out.append(ch)
                i += 1
        elif state == "string":
            out.append(ch)
            if ch == "\\" and i + 1 < length:
                out.append(text[i + 1])
                i += 2
                continue
            if ch == '"':
                state = "code"
            i += 1
        else:
            out.append(ch)
            if ch == "\\" and i + 1 < length:
                out.append(text[i + 1])
                i += 2
                continue
            if ch == "'":
                state = "code"
            i += 1
    return "".join(out)


_PP_NUMBER = re.compile(
    r"(?:0[xX][0-9A-Fa-f]+|0[bB][01]+|\d+)[uUlL]*"
)
_PP_CHARACTER = re.compile(
    r"'(?:\\(?:[abfnrtv\\'\"?]|x[0-9A-Fa-f]+|[0-7]{1,3})|[^'\\])'"
)
_PP_IDENTIFIER = re.compile(r"[A-Za-z_]\w*")
_PP_TWO_CHAR = {"||", "&&", "==", "!=", "<=", ">=", "<<", ">>"}
_PP_ONE_CHAR = set("+-*/%!~&|^<>?:()")


def _pp_integer(text):
    """Parse a C integer literal ( decimal, octal, hex or binary )."""
    value = re.sub(r"[uUlL]+$", "", text)
    if value[:2] in {"0x", "0X"}:
        return int(value[2:], 16)
    if value[:2] in {"0b", "0B"}:
        return int(value[2:], 2)
    if len(value) > 1 and value[0] == "0":
        return int(value[1:], 8)
    return int(value, 10)


def _pp_character(text):
    content = text[1:-1]
    if content.startswith("\\"):
        escapes = {
            "a": 7,
            "b": 8,
            "f": 12,
            "n": 10,
            "r": 13,
            "t": 9,
            "v": 11,
            "\\": 92,
            "'": 39,
            '"': 34,
            "?": 63,
        }
        escaped = content[1:]
        if escaped in escapes:
            return escapes[escaped]
        if escaped.startswith("x"):
            return int(escaped[1:], 16)
        return int(escaped, 8)
    return ord(content)


def _pp_tokenize(expression):
    tokens = []
    index = 0
    while index < len(expression):
        character = expression[index]
        if character.isspace():
            index += 1
            continue
        if character.isdigit():
            match = _PP_NUMBER.match(expression, index)
            if not match:
                raise ValueError("invalid numeric literal")
            tokens.append(("number", _pp_integer(match.group(0))))
            index = match.end()
            continue
        if character == "'":
            match = _PP_CHARACTER.match(expression, index)
            if not match:
                raise ValueError("invalid character constant")
            tokens.append(("number", _pp_character(match.group(0))))
            index = match.end()
            continue
        if character.isalpha() or character == "_":
            match = _PP_IDENTIFIER.match(expression, index)
            tokens.append(("identifier", match.group(0)))
            index = match.end()
            continue
        two = expression[index : index + 2]
        if two in _PP_TWO_CHAR:
            tokens.append(("operator", two))
            index += 2
            continue
        if character in _PP_ONE_CHAR:
            tokens.append(("operator", character))
            index += 1
            continue
        raise ValueError(f"unsupported character {character!r}")
    return tokens


class _PPParser:
    """Recursive-descent parser for the C preprocessor #if grammar."""

    def __init__(self, tokens, macros):
        self.tokens = tokens
        self.position = 0
        self.macros = macros

    def peek(self):
        return self.tokens[self.position] if self.position < len(self.tokens) else None

    def match(self, value):
        token = self.peek()
        if token is not None and token[1] == value:
            self.position += 1
            return True
        return False

    def expect(self, value):
        if not self.match(value):
            raise ValueError(f"expected {value!r}")

    def parse(self):
        if not self.tokens:
            raise ValueError("empty preprocessor expression")
        node = self.conditional()
        if self.peek() is not None:
            raise ValueError("unexpected token in preprocessor expression")
        return node

    def conditional(self):
        condition = self.logical_or()
        if self.match("?"):
            when_true = self.conditional()
            self.expect(":")
            when_false = self.conditional()
            return ("conditional", condition, when_true, when_false)
        return condition

    def logical_or(self):
        node = self.logical_and()
        while self.match("||"):
            node = ("logical_or", node, self.logical_and())
        return node

    def logical_and(self):
        node = self.bitwise_or()
        while self.match("&&"):
            node = ("logical_and", node, self.bitwise_or())
        return node

    def bitwise_or(self):
        node = self.bitwise_xor()
        while self.match("|"):
            node = ("binary", "|", node, self.bitwise_xor())
        return node

    def bitwise_xor(self):
        node = self.bitwise_and()
        while self.match("^"):
            node = ("binary", "^", node, self.bitwise_and())
        return node

    def bitwise_and(self):
        node = self.equality()
        while self.match("&"):
            node = ("binary", "&", node, self.equality())
        return node

    def equality(self):
        node = self.relational()
        while True:
            if self.match("=="):
                node = ("binary", "==", node, self.relational())
            elif self.match("!="):
                node = ("binary", "!=", node, self.relational())
            else:
                return node

    def relational(self):
        node = self.shift()
        while True:
            for operator in ("<=", ">=", "<", ">"):
                if self.match(operator):
                    node = ("binary", operator, node, self.shift())
                    break
            else:
                return node

    def shift(self):
        node = self.additive()
        while True:
            if self.match("<<"):
                node = ("binary", "<<", node, self.additive())
            elif self.match(">>"):
                node = ("binary", ">>", node, self.additive())
            else:
                return node

    def additive(self):
        node = self.multiplicative()
        while True:
            if self.match("+"):
                node = ("binary", "+", node, self.multiplicative())
            elif self.match("-"):
                node = ("binary", "-", node, self.multiplicative())
            else:
                return node

    def multiplicative(self):
        node = self.unary()
        while True:
            if self.match("*"):
                node = ("binary", "*", node, self.unary())
            elif self.match("/"):
                node = ("binary", "/", node, self.unary())
            elif self.match("%"):
                node = ("binary", "%", node, self.unary())
            else:
                return node

    def unary(self):
        for operator in ("!", "~", "+", "-"):
            if self.match(operator):
                return ("unary", operator, self.unary())
        return self.primary()

    def primary(self):
        token = self.peek()
        if token is None:
            raise ValueError("missing preprocessor operand")
        kind, value = token
        if kind == "number":
            self.position += 1
            return ("number", value)
        if kind == "identifier":
            self.position += 1
            if value == "defined":
                if self.match("("):
                    name_token = self.peek()
                    if name_token is None or name_token[0] != "identifier":
                        raise ValueError("defined expects a macro name")
                    self.position += 1
                    self.expect(")")
                else:
                    name_token = self.peek()
                    if name_token is None or name_token[0] != "identifier":
                        raise ValueError("defined expects a macro name")
                    self.position += 1
                return ("defined", name_token[1])
            return ("identifier", value)
        if self.match("("):
            node = self.conditional()
            self.expect(")")
            return node
        raise ValueError(f"unexpected token {value!r}")


def _macro_number(name, macros, seen=None):
    """Resolve an object-like macro to an integer, expanding expressions."""
    seen = set() if seen is None else set(seen)
    if name in seen or name not in macros:
        return 0
    value = macros[name]
    if isinstance(value, int):
        return value
    if not isinstance(value, str) or not value.strip():
        return 0
    seen.add(name)
    return _pp_evaluate(value, macros, seen)


def _pp_evaluate(expression, macros, seen=None):
    tokens = _pp_tokenize(expression)
    parser = _PPParser(_pp_expand_tokens(tokens, macros, seen), macros)
    node = parser.parse()
    seen = set() if seen is None else seen

    def trunc_division(left, right):
        if not right:
            raise ZeroDivisionError("division by zero in preprocessor expression")
        quotient = abs(left) // abs(right)
        return -quotient if (left < 0) != (right < 0) else quotient

    def evaluate(current):
        kind = current[0]
        if kind == "number":
            return current[1]
        if kind == "defined":
            return 1 if current[1] in macros else 0
        if kind == "identifier":
            return _macro_number(current[1], macros, seen)
        if kind == "unary":
            value = evaluate(current[2])
            operation = current[1]
            if operation == "!":
                return 0 if value else 1
            if operation == "~":
                return ~value
            if operation == "+":
                return value
            if operation == "-":
                return -value
            raise ValueError("unsupported unary operator")
        if kind == "logical_and":
            return 1 if evaluate(current[1]) and evaluate(current[2]) else 0
        if kind == "logical_or":
            return 1 if evaluate(current[1]) or evaluate(current[2]) else 0
        if kind == "conditional":
            return (
                evaluate(current[2])
                if evaluate(current[1])
                else evaluate(current[3])
            )
        if kind == "binary":
            left = evaluate(current[2])
            right = evaluate(current[3])
            operation = current[1]
            if operation == "|":
                return left | right
            if operation == "^":
                return left ^ right
            if operation == "&":
                return left & right
            if operation == "==":
                return 1 if left == right else 0
            if operation == "!=":
                return 1 if left != right else 0
            if operation == "<":
                return 1 if left < right else 0
            if operation == "<=":
                return 1 if left <= right else 0
            if operation == ">":
                return 1 if left > right else 0
            if operation == ">=":
                return 1 if left >= right else 0
            if operation == "<<":
                return left << right
            if operation == ">>":
                return left >> right
            if operation == "+":
                return left + right
            if operation == "-":
                return left - right
            if operation == "*":
                return left * right
            if operation == "/":
                return trunc_division(left, right)
            if operation == "%":
                return left - trunc_division(left, right) * right
            raise ValueError("unsupported binary operator")
        raise ValueError("unsupported preprocessor node")

    return int(evaluate(node))


def _pp_expand_tokens(tokens, macros, active=None):
    """Expand object-like macros as tokens, not as parenthesized values.

    ``defined`` is resolved before any operand expansion. Function-like macros
    are not expanded; their identifier becomes 0 and a following invocation
    fails to parse, which surfaces a warning instead of guessing a signature.
    """
    active = set() if active is None else set(active)
    expanded = []
    index = 0
    while index < len(tokens):
        kind, value = tokens[index]
        if kind == "identifier" and value == "defined":
            index += 1
            if index < len(tokens) and tokens[index] == ("operator", "("):
                index += 1
                if index >= len(tokens) or tokens[index][0] != "identifier":
                    raise ValueError("defined expects a macro name")
                name = tokens[index][1]
                index += 1
                if index >= len(tokens) or tokens[index] != ("operator", ")"):
                    raise ValueError("defined expects a closing parenthesis")
                index += 1
            else:
                if index >= len(tokens) or tokens[index][0] != "identifier":
                    raise ValueError("defined expects a macro name")
                name = tokens[index][1]
                index += 1
            expanded.append(("number", 1 if name in macros else 0))
            continue
        if kind == "identifier":
            index += 1
            if value in active:
                raise ValueError(f"recursive macro expansion: {value}")
            if value not in macros:
                expanded.append(("number", 0))
                continue
            replacement = macros[value]
            if replacement is None:
                expanded.append(("number", 0))
                continue
            if isinstance(replacement, int):
                expanded.append(("number", replacement))
                continue
            if not isinstance(replacement, str):
                expanded.append(("number", 0))
                continue
            if not replacement.strip():
                continue
            expanded.extend(
                _pp_expand_tokens(
                    _pp_tokenize(replacement), macros, active | {value}
                )
            )
            continue
        expanded.append((kind, value))
        index += 1
    return expanded


def _eval_condition_state(expression, macros, warnings=None):
    """Return True, False or None for an unparseable condition.

    The evaluator follows C operator precedence, expands object-like macro
    tokens recursively, and short-circuits ``&&``, ``||`` and ``?:``.
    Unknown identifiers are false. ``None`` means the condition cannot be
    evaluated; callers keep every possible branch and record a warning.
    """
    text = expression.strip()
    if not text:
        return False
    try:
        return bool(_pp_evaluate(text, macros))
    except (ValueError, ZeroDivisionError, OverflowError, RecursionError):
        if warnings is not None:
            warnings.append(f"cannot evaluate preprocessor condition: {expression!r}")
        return None


def _eval_condition(expression, macros, warnings=None):
    """Boolean compatibility wrapper; unknown conditions keep their branch."""
    return _eval_condition_state(expression, macros, warnings) is not False


def _combine_condition(parent, condition):
    """Combine a parent frame state with a child condition (None = unknown)."""
    if parent is False:
        return False
    if parent is True:
        return condition
    return None if condition is not False else False


def _filter_conditionals(text, macros=None, keep_directives=False, warnings=None):
    """Blank inactive conditional branches while preserving line numbers.

    Conditional directives themselves are blanked. Non-conditional active
    directives remain when ``keep_directives`` is true, so callers such as
    the pack parser can still see active ``#pragma pack`` lines.
    """
    macros = dict(DEFAULT_MACROS if macros is None else macros)
    physical = text.splitlines()
    output = []
    frames = []
    index = 0
    while index < len(physical):
        line = physical[index]
        if not line.lstrip().startswith("#"):
            state = frames[-1]["state"] if frames else True
            output.append(line if state is not False else "")
            index += 1
            continue
        logical = line
        span = 1
        while logical.rstrip().endswith("\\") and index + span < len(physical):
            logical = logical.rstrip()[:-1].rstrip() + " " + physical[index + span].strip()
            span += 1
        match = re.match(r"^\s*#\s*(\w+)\b(.*)$", logical, re.S)
        directive = match.group(1).lower() if match else ""
        argument = match.group(2).strip() if match else ""
        parent_state = frames[-1]["state"] if frames else True
        if directive in {"if", "ifdef", "ifndef"}:
            if directive == "ifdef":
                condition = argument in macros
            elif directive == "ifndef":
                condition = argument not in macros
            else:
                condition = _eval_condition_state(argument, macros, warnings)
            state = _combine_condition(parent_state, condition)
            frames.append(
                {
                    "parent": parent_state,
                    "state": state,
                    "taken": state,
                    "else": False,
                }
            )
            output.extend([""] * span)
        elif directive == "elif":
            if frames:
                frame = frames[-1]
                condition = _eval_condition_state(argument, macros, warnings)
                if frame["parent"] is False or frame["else"]:
                    state = False
                elif frame["taken"] is True:
                    state = False
                elif frame["taken"] is None:
                    state = None if condition is not False else False
                else:
                    state = _combine_condition(frame["parent"], condition)
                frame["state"] = state
                if frame["taken"] is not True:
                    if state is True:
                        frame["taken"] = True
                    elif state is None:
                        frame["taken"] = None
            output.extend([""] * span)
        elif directive == "else":
            if frames:
                frame = frames[-1]
                if frame["parent"] is False or frame["else"]:
                    state = False
                elif frame["taken"] is True:
                    state = False
                elif frame["taken"] is None:
                    state = None
                else:
                    state = _combine_condition(frame["parent"], True)
                frame["state"] = state
                if frame["taken"] is not True:
                    frame["taken"] = True
                frame["else"] = True
            output.extend([""] * span)
        elif directive == "endif":
            if frames:
                frames.pop()
            output.extend([""] * span)
        elif parent_state is False:
            output.extend([""] * span)
        else:
            if parent_state is True and directive == "define":
                definition = re.match(r"([A-Za-z_]\w*)(.*)$", argument, re.S)
                if definition:
                    name, tail = definition.group(1), definition.group(2)
                    macros[name] = None if tail.startswith("(") else tail.strip()
            elif parent_state is True and directive == "undef":
                macros.pop(argument, None)
            if keep_directives:
                output.append(line)
                output.extend([""] * (span - 1))
            else:
                output.extend([""] * span)
        index += span
    return "\n".join(output)


def strip_preprocessor(text, warnings=None):
    """Drop preprocessor directives including backslash-continued macros.

    Inactive platform branches are evaluated first, so PS3/POSIX/server
    declarations cannot shift the Windows vtable slots. Macro bodies such as
    ``struct callbackname##_t {`` are still removed with their continuations.
    """
    filtered = _filter_conditionals(text, warnings=warnings)
    output = []
    continued = False
    for line in filtered.splitlines():
        if continued:
            continued = line.rstrip().endswith("\\")
            output.append("")
            continue
        if re.match(r"^\s*#", line):
            continued = line.rstrip().endswith("\\")
            output.append("")
            continue
        output.append(line)
    return "\n".join(output)


def matching_brace(text, opening):
    depth = 0
    for index in range(opening, len(text)):
        if text[index] == "{":
            depth += 1
        elif text[index] == "}":
            depth -= 1
            if depth == 0:
                return index
    raise ValueError("unbalanced braces")


def matching_paren(text, opening):
    depth = 0
    for index in range(opening, len(text)):
        if text[index] == "(":
            depth += 1
        elif text[index] == ")":
            depth -= 1
            if depth == 0:
                return index
    raise ValueError("unbalanced parentheses")


_DESTRUCTOR_DECLARATION = re.compile(
    r"\bvirtual\s+(?:(?:inline|constexpr)\s+)*~([A-Za-z_]\w*)\s*"
    r"\(\s*(?:void\s*)?\)\s*"
    r"(?:noexcept(?:\s*\([^)]*\))?\s*)?"
    r"(?:override\s*)?"
    r"(?:=\s*(?:0|default)\s*;|\{)",
    re.S,
)


def parse_methods(class_body):
    """Parse pure virtual methods and virtual destructors in declaration order.

    A virtual destructor occupies a vtable slot even when it is not a pure
    interface method. It is recorded as an uncataloged destructor marker so
    slot assignment shifts every following method correctly; catalog import
    skips the marker and the generated table leaves that slot pass-through.
    """
    methods = []
    for match in re.finditer(r"\bvirtual\b([^;{}]*?)=\s*0\s*;", class_body, re.S):
        declaration = clean_whitespace(match.group(1))
        if declaration.lstrip().startswith("~"):
            continue
        opening = declaration.find("(")
        if opening <= 0:
            continue
        prefix = declaration[:opening].strip()
        name_match = re.search(r"([A-Za-z_]\w*)$", prefix)
        if not name_match or name_match.group(1).startswith("~"):
            continue
        name = name_match.group(1)
        return_type = prefix[: name_match.start()].strip()
        if not return_type:
            continue
        closing = matching_paren(declaration, opening)
        if declaration[closing + 1 :].strip() not in {"", "const"}:
            continue
        parameters = declaration[opening + 1 : closing].strip()
        if parameters == "void":
            parameters = ""
        signature = f"{return_type} {name}({parameters})"
        profile, error = steam_abi.abi_profile(signature, name)
        method = {
            "name": name,
            "signature": signature,
        }
        if profile is None:
            method["parseError"] = error
        else:
            method.update(profile)
            scalar, tolerant = steam_abi.abi_flags(
                profile["returns"], profile["arguments"]
            )
            method["abiStable"] = scalar
            method["tolerantEligible"] = tolerant
        methods.append((match.start(), method))
    for match in _DESTRUCTOR_DECLARATION.finditer(class_body):
        methods.append(
            (
                match.start(),
                {
                    "name": "~" + match.group(1),
                    "signature": "virtual ~" + match.group(1) + "()",
                    "destructor": True,
                },
            )
        )
    methods.sort(key=lambda item: item[0])
    return [method for _, method in methods]


def _layout_pack_values(text, warnings=None):
    """Return the active #pragma pack value for every source line."""
    text = _filter_conditionals(text, keep_directives=True, warnings=warnings)
    values = []
    stack = []
    current = None
    for line in text.splitlines():
        values.append(stack[-1] if stack else current)
        match = re.match(r"^\s*#\s*pragma\s+pack\s*\((.*?)\)", line, re.I)
        if not match:
            continue
        arguments = [part.strip() for part in match.group(1).split(",") if part.strip()]
        if not arguments:
            stack = []
            current = None
            continue
        first = arguments[0].lower()
        if first == "push":
            if len(arguments) > 1 and arguments[1].isdigit():
                value = int(arguments[1])
            else:
                value = stack[-1] if stack else current
            stack.append(value)
        elif first == "pop":
            if stack:
                stack.pop()
        elif first.isdigit():
            current = int(first)
    return values


def _layout_integer_constants(texts, warnings=None):
    """Resolve simple compile-time constants used in array bounds."""
    constants = {}
    for text in texts:
        without_comments = strip_comments(text)
        for match in re.finditer(r"#\s*define\s+([A-Za-z_]\w*)\s+([^\n]+)", without_comments):
            name, expression = match.group(1), match.group(2).strip()
            if expression and not expression.endswith("\\"):
                constants.setdefault(name, expression)
        code = strip_preprocessor(without_comments, warnings)
        for match in re.finditer(
            r"\bconst\s+[A-Za-z_][\w\s:]*?\b(\w+)\s*=\s*([^;{}]+);",
            code,
        ):
            constants.setdefault(match.group(1), match.group(2).strip())
        for match in re.finditer(r"\benum\b[^{;]*\{([^{}]*)\}", code):
            for entry in match.group(1).split(","):
                name, separator, expression = entry.partition("=")
                name = name.strip()
                if separator and re.fullmatch(r"[A-Za-z_]\w*", name):
                    constants.setdefault(name, expression.strip())

    def evaluate(expression, seen=()):
        expression = expression.strip()
        expression = re.sub(
            r"\b(0[xX][0-9A-Fa-f]+|\d+)[uUlL]+\b", r"\1", expression
        )
        try:
            tree = ast.parse(expression, mode="eval")
        except SyntaxError:
            return None

        def visit(node):
            if isinstance(node, ast.Expression):
                return visit(node.body)
            if isinstance(node, ast.Constant) and isinstance(node.value, int):
                return node.value
            if isinstance(node, ast.UnaryOp) and isinstance(node.op, (ast.UAdd, ast.USub)):
                value = visit(node.operand)
                if value is None:
                    return None
                return value if isinstance(node.op, ast.UAdd) else -value
            if isinstance(node, ast.BinOp):
                left = visit(node.left)
                right = visit(node.right)
                if left is None or right is None:
                    return None
                operations = {
                    ast.Add: lambda a, b: a + b,
                    ast.Sub: lambda a, b: a - b,
                    ast.Mult: lambda a, b: a * b,
                    ast.FloorDiv: lambda a, b: a // b if b else None,
                    ast.Div: lambda a, b: a // b if b else None,
                    ast.Mod: lambda a, b: a % b if b else None,
                    ast.LShift: lambda a, b: a << b,
                    ast.RShift: lambda a, b: a >> b,
                    ast.BitOr: lambda a, b: a | b,
                    ast.BitAnd: lambda a, b: a & b,
                    ast.BitXor: lambda a, b: a ^ b,
                }
                for kind, operation in operations.items():
                    if isinstance(node.op, kind):
                        return operation(left, right)
                return None
            if isinstance(node, ast.Name):
                if node.id in seen or node.id not in constants:
                    return None
                return evaluate(constants[node.id], seen + (node.id,))
            return None

        return visit(tree)

    def substitute(expression):
        value = evaluate(expression)
        return str(value) if value is not None else expression

    return substitute


_DECLARATION_KEYWORDS = re.compile(
    r"^(enum|typedef|using|friend|static_assert|template|static|virtual|"
    r"inline|explicit|constexpr|consteval|thread_local)\b"
)
_NESTED_TYPE = re.compile(r"^(enum|struct|class|union)\b")
_FUNCTION_POINTER_HEAD = re.compile(
    r"\(\s*(?:(?:__\w+\s+)|(?:[A-Za-z_]\w*\s*::\s*))*\*+\s*"
    r"(?:const\s+)?[A-Za-z_]\w*\s*(?:\[[^\]]*\])?\s*\)"
)


def _top_level_initializer_equals(text):
    """Return whether text has an assignment outside nested delimiters."""
    parens = brackets = braces = 0
    angle = 0
    index = 0
    while index < len(text):
        character = text[index]
        following = text[index : index + 2]
        if character == "(":
            parens += 1
        elif character == ")" and parens:
            parens -= 1
        elif character == "[":
            brackets += 1
        elif character == "]" and brackets:
            brackets -= 1
        elif character == "{":
            braces += 1
        elif character == "}" and braces:
            braces -= 1
        elif character == "<" and following not in {"<=", "<<"}:
            before = text[:index].rstrip()
            if (
                before
                and re.search(r"(?:[A-Za-z_]\w*|::|>)$", before)
                and not re.search(r"\boperator\s*$", before)
            ):
                angle += 1
        elif character == ">" and angle and text[index - 1 : index] != "-":
            if following != ">=":
                angle -= 1
        elif character == "=":
            if (
                parens == 0
                and brackets == 0
                and braces == 0
                and angle == 0
                and following != "=="
                and text[index - 1 : index] not in {"=", "!", "<", ">"}
                and not re.search(r"\boperator\s*$", text[:index])
            ):
                return True
        index += 1
    return False


def _first_declarator_paren(text):
    """Find the first parenthesis that belongs to a declarator, not a type."""
    index = 0
    angle = 0
    while index < len(text):
        character = text[index]
        following = text[index : index + 2]
        if character == "<" and following not in {"<=", "<<"}:
            before = text[:index].rstrip()
            if (
                before
                and re.search(r"(?:[A-Za-z_]\w*|::|>)$", before)
                and not re.search(r"\boperator\s*$", before)
            ):
                angle += 1
        elif character == ">" and angle and text[index - 1 : index] != "-":
            if following != ">=":
                angle -= 1
        elif character == "(" and angle == 0:
            before = text[:index].rstrip()
            if re.search(
                r"\b(?:decltype|alignas|__declspec|__attribute__|noexcept|"
                r"sizeof|alignof)\s*$",
                before,
            ):
                try:
                    index = matching_paren(text, index) + 1
                except ValueError:
                    return None
                continue
            return index
        index += 1
    return None


def _function_pointer_declaration(text):
    opening = _first_declarator_paren(text)
    if opening is None:
        return False
    return bool(_FUNCTION_POINTER_HEAD.match(text[opening:]))


def _method_declaration(text):
    if _function_pointer_declaration(text):
        return False
    opening = _first_declarator_paren(text)
    if opening is None:
        return False
    return not _top_level_initializer_equals(text[:opening])


def _skip_layout_declaration(statement):
    stripped = statement.lstrip()
    if _DECLARATION_KEYWORDS.match(stripped):
        return True
    return _method_declaration(stripped)


def _find_declaration_end(text, start):
    """Find the semicolon ending a declaration after a nested brace block."""
    parens = brackets = braces = 0
    for index in range(start, len(text)):
        character = text[index]
        if character == "(":
            parens += 1
        elif character == ")" and parens:
            parens -= 1
        elif character == "[":
            brackets += 1
        elif character == "]" and brackets:
            brackets -= 1
        elif character == "{":
            braces += 1
        elif character == "}":
            if braces == 0:
                return None
            braces -= 1
        elif character == ";" and parens == 0 and brackets == 0 and braces == 0:
            return index
    return None


def _inline_method_prefix(prefix):
    text = prefix.strip()
    if not text or _NESTED_TYPE.match(text):
        return False
    if re.match(r"^(typedef|using|friend|static_assert|template)\b", text):
        return False
    text = re.sub(
        r"^(?:(?:virtual|inline|explicit|constexpr|consteval|static|"
        r"__forceinline|__inline|extern)\s+)+",
        "",
        text,
    )
    if not text:
        return False
    if _top_level_initializer_equals(text):
        return False
    if _function_pointer_declaration(text):
        return False
    return _first_declarator_paren(text) is not None


def extract_layout_members(body):
    """Extract data members from a class/struct body.

    Inline method bodies and method declarations are skipped; function-pointer
    members, brace-initialized members and nested anonymous
    unions/aggregates are kept because they contribute to the layout. Both
    preprocessor branches of a declaration are retained ( the fingerprint is
    conservative and does not claim to evaluate endianness or platform macros ).
    """
    body = re.sub(r"\b(?:public|private|protected)\s*:", " ", body)
    members = []
    index = 0
    start = 0
    length = len(body)
    while index < length:
        character = body[index]
        if character == ";":
            statement = clean_whitespace(body[start:index])
            if statement and not _skip_layout_declaration(statement):
                members.append(statement)
            index += 1
            start = index
            continue
        if character == "{":
            prefix = clean_whitespace(body[start:index])
            closing = matching_brace(body, index)
            if _inline_method_prefix(prefix):
                # An inline method body ends at the closing brace. Unlike a
                # nested type declaration it is not normally followed by ';',
                # so never scan forward to the next member's semicolon.
                following = closing + 1
                while following < length and body[following].isspace():
                    following += 1
                if following < length and body[following] == ";":
                    following += 1
                index = following
                start = index
                continue
            semicolon = _find_declaration_end(body, closing + 1)
            if semicolon is None:
                raise ValueError("unterminated member declaration")
            trailing = clean_whitespace(body[closing + 1 : semicolon])
            stripped = prefix.lstrip()
            if re.search(r"\benum\b", stripped) or re.match(
                r"^(typedef|using|friend|static|template)\b", stripped
            ):
                index = semicolon + 1
                start = index
                continue
            named = re.match(r"^(struct|class|union)\s+(\w+)", stripped)
            if named and not trailing:
                index = semicolon + 1
                start = index
                continue
            if re.match(r"^(struct|class|union)\b", stripped):
                statement = clean_whitespace(body[start:semicolon])
                if statement:
                    members.append(statement)
                index = semicolon + 1
                start = index
                continue
            # A data member with a brace initializer, including brace
            # initializers of function-pointer members.
            statement = clean_whitespace(body[start:semicolon])
            if statement and not _skip_layout_declaration(statement):
                members.append(statement)
            index = semicolon + 1
            start = index
            continue
        index += 1
    return members


def _layout_closure(layouts, name, stack=()):
    record = layouts[name]
    dependencies = []
    for dependency in record["dependencies"]:
        if dependency in stack or dependency not in layouts:
            dependencies.append({"name": dependency, "cycle": True})
        else:
            dependencies.append(
                {"name": dependency, "layout": _layout_closure(layouts, dependency, stack + (name,))}
            )
    return {
        "kind": record["kind"],
        "pack": record["pack"],
        "members": record["members"],
        "dependencies": dependencies,
    }


def parse_layouts(texts, warnings=None):
    """Parse struct/class data layouts from already-read header texts."""
    warnings = warnings if warnings is not None else []
    substitute = _layout_integer_constants(list(texts.values()), warnings)
    definitions = []
    for header, text in texts.items():
        without_comments = strip_comments(text)
        code = strip_preprocessor(without_comments, warnings)
        packs = _layout_pack_values(without_comments, warnings)
        for match in re.finditer(
            r"\b(struct|class)\s+([A-Za-z_]\w*)\s*(?::[^;{]*)?\{", code
        ):
            kind, name = match.group(1), match.group(2)
            if name.startswith("ISteam"):
                continue
            opening = match.end() - 1
            try:
                closing = matching_brace(code, opening)
            except ValueError:
                warnings.append(f"{header}: {name} has unbalanced braces")
                continue
            try:
                members = extract_layout_members(code[opening + 1 : closing])
            except ValueError as error:
                warnings.append(f"{header}: {name} layout cannot be parsed: {error}")
                continue
            if not members:
                continue
            line = code.count("\n", 0, match.start())
            definitions.append(
                {
                    "kind": kind,
                    "name": name,
                    "header": header,
                    "pack": packs[line] if line < len(packs) else None,
                    "members": [
                        re.sub(
                            r"\[([^\]]+)\]",
                            lambda bound: "[" + substitute(bound.group(1)) + "]",
                            member,
                        )
                        for member in members
                    ],
                }
            )

    names = {definition["name"] for definition in definitions}
    layouts = {}
    for definition in definitions:
        name = definition["name"]
        if name in layouts:
            if layouts[name]["members"] != definition["members"]:
                warnings.append(
                    f"{definition['header']}: {name} has more than one layout definition"
                )
            continue
        members = definition["members"]
        dependencies = sorted(
            {
                identifier
                for member in members
                for identifier in re.findall(r"\b[A-Za-z_]\w*\b", member)
                if identifier != name and identifier in names
            }
        )
        layouts[name] = {
            "kind": definition["kind"],
            "header": definition["header"],
            "pack": definition["pack"],
            "members": members,
            "dependencies": dependencies,
        }

    for name in layouts:
        closure = _layout_closure(layouts, name, (name,))
        layouts[name]["hash"] = hashlib.sha256(
            json.dumps(closure, separators=(",", ":")).encode("utf-8")
        ).hexdigest()
    return layouts


def interface_version_macro(class_name):
    if not class_name.startswith("ISteam"):
        return None
    return class_name[1:].upper() + "_INTERFACE_VERSION"


def parse_headers(label, directory, header_names, warnings):
    """Parse one SDK header directory into interface/method records."""
    directory = Path(directory)
    raw = {}
    for name in sorted(set(header_names)):
        matches = sorted(
            {
                path.resolve()
                for path in directory.rglob(name)
                if path.is_file()
            }
        )
        if not matches:
            raise ValueError(
                f"{label}: required header {name} is missing from {directory}"
            )
        contents = [path.read_bytes() for path in matches]
        if any(content != contents[0] for content in contents[1:]):
            raise ValueError(
                f"{label}: header {name} has multiple different copies: "
                + ", ".join(str(path) for path in matches)
            )
        raw[name] = matches[0].read_text(
            encoding="utf-8-sig", errors="replace"
        )

    macros = {}
    for text in raw.values():
        for match in re.finditer(
            r'#\s*define\s+(\w+)_INTERFACE_VERSION\s+"([^"]+)"', text
        ):
            macros[match.group(1) + "_INTERFACE_VERSION"] = match.group(2)

    found = {}
    for text in raw.values():
        without_comments = strip_comments(text)
        code = strip_preprocessor(without_comments, warnings)
        for match in re.finditer(r"\bclass\s+(ISteam\w+)\s*(?::[^;{]*)?\s*\{", code):
            class_name = match.group(1)
            opening = match.end() - 1
            try:
                closing = matching_brace(code, opening)
            except ValueError:
                warnings.append(f"{label}: {class_name} has unbalanced braces")
                continue
            body = code[opening + 1 : closing]
            macro = interface_version_macro(class_name)
            version_string = macros.get(macro) if macro else None
            if version_string is None:
                continue
            number_match = re.search(r"(\d+)$", version_string)
            if not number_match:
                warnings.append(
                    f"{label}: {class_name} version {version_string!r} has no number"
                )
                continue
            number = int(number_match.group(1))
            interface_id = class_name + f"{number:03d}"
            methods = parse_methods(body)
            for method in methods:
                if "parseError" in method:
                    warnings.append(
                        f"{label}: {interface_id} {method['name']} cannot be classified: {method['parseError']}"
                    )
            found[interface_id] = {
                "family": class_name,
                "versionString": version_string,
                "versionNumber": number,
                "methods": methods,
            }

    return {
        "label": label,
        "files": {
            name: header_digest(text)
            for name, text in raw.items()
        },
        "interfaces": found,
        "layouts": parse_layouts(raw, warnings),
    }


def assign_vtable_slots(methods):
    """Assign MSVC x86/x64 vtable slots from header declaration order.

    MSVC places every same-name overload group at the position of that name's
    first declaration and reverses the group there. All other methods keep
    their declaration order.
    """
    declared = [dict(method) for method in methods]
    ordered = []
    emitted = set()
    for method in declared:
        name = method["name"]
        if name in emitted:
            continue
        emitted.add(name)
        ordered.extend(
            reversed([entry for entry in declared if entry["name"] == name])
        )
    for slot, method in enumerate(ordered):
        method["slot"] = slot
    return ordered
