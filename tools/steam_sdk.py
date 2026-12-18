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


def strip_preprocessor(text):
    return "\n".join(
        "" if re.match(r"^\s*#", line) else line for line in text.splitlines()
    )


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


def parse_methods(class_body):
    """Parse pure virtual methods in declaration order, with ABI profile."""
    methods = []
    for match in re.finditer(r"\bvirtual\b([^;{}]*?)=\s*0\s*;", class_body, re.S):
        declaration = clean_whitespace(match.group(1))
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
        methods.append(method)
    return methods


def _layout_pack_values(text):
    """Return the active #pragma pack value for every source line."""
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


def _layout_integer_constants(texts):
    """Resolve simple compile-time constants used in array bounds."""
    constants = {}
    for text in texts:
        without_comments = strip_comments(text)
        for match in re.finditer(r"#\s*define\s+([A-Za-z_]\w*)\s+([^\n]+)", without_comments):
            name, expression = match.group(1), match.group(2).strip()
            if expression and not expression.endswith("\\"):
                constants.setdefault(name, expression)
        code = strip_preprocessor(without_comments)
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
    substitute = _layout_integer_constants(list(texts.values()))
    definitions = []
    for header, text in texts.items():
        without_comments = strip_comments(text)
        code = strip_preprocessor(without_comments)
        packs = _layout_pack_values(without_comments)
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
        code = strip_preprocessor(without_comments)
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
