using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

internal static class PublicApi
{
    private const BindingFlags DeclaredPublic =
        BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    internal static SortedDictionary<string, object> Describe(Assembly assembly)
    {
        var types = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var type in assembly.GetExportedTypes())
        {
            types[type.FullName!] = new
            {
                Attributes = type.Attributes.ToString(),
                Base = type.BaseType?.ToString(),
                Interfaces = Sorted(type.GetInterfaces(), parent => parent.ToString()),
                Constructors = Sorted(type.GetConstructors(), ctor => Parameters(ctor.GetParameters())),
                Fields = Sorted(type.GetFields(DeclaredPublic), DescribeField),
                Properties = Sorted(type.GetProperties(DeclaredPublic), DescribeProperty),
                Methods = Sorted(type.GetMethods(DeclaredPublic), DescribeMethod),
            };
        }

        return types;
    }

    // Reflection order is not part of the stored contract. Sort the complete declarations.
    private static string[] Sorted<T>(IEnumerable<T> members, Func<T, string> describe) =>
        members.Select(describe).Order(StringComparer.Ordinal).ToArray();

    private static string DescribeProperty(PropertyInfo property) =>
        $"{property.PropertyType} {property.Name} get={property.CanRead} set={property.CanWrite}";

    private static string DescribeField(FieldInfo field)
    {
        var declaration = $"{field.Attributes} {field.FieldType} {field.Name}";
        return field.IsLiteral
            ? declaration
                + " = "
                + Convert.ToString(field.GetRawConstantValue(), CultureInfo.InvariantCulture)
            : declaration;
    }

    private static string DescribeMethod(MethodInfo method)
    {
        var signature =
            $"{method.Attributes} {method.ReturnType} {method.Name}({Parameters(method.GetParameters())})";
        var exports = method
            .GetCustomAttributesData()
            .Where(attribute => attribute.AttributeType.Name == nameof(UnmanagedCallersOnlyAttribute))
            .Select(attribute => attribute.ToString());
        return signature + string.Join(";", exports);
    }

    private static string Parameters(ParameterInfo[] parameters) =>
        string.Join(",", parameters.Select(DescribeParameter));

    private static string DescribeParameter(ParameterInfo parameter)
    {
        var declaration = $"{parameter.Attributes} {parameter.ParameterType} {parameter.Name}";
        if (!parameter.HasDefaultValue)
        {
            return declaration;
        }

        var defaultValue = parameter.DefaultValue switch
        {
            null => "null",
            string value => JsonSerializer.Serialize(value),
            var other => Convert.ToString(other, CultureInfo.InvariantCulture),
        };
        return declaration + " = " + defaultValue;
    }
}
