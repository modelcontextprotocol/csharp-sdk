using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ModelContextProtocol.Server;

/// <summary>Gets the active value of a C# union without requiring a .NET 11 target framework.</summary>
internal static class UnionResultHelper
{
    private const string UnionInterfaceName = "System.Runtime.CompilerServices.IUnion";

    // The SDK also targets frameworks where IUnion does not exist. Cache the interface
    // property per return type, without keeping collectible application types alive.
    private static readonly ConditionalWeakTable<Type, UnionValueAccessor> s_accessors = new();

    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "The generated C# union implements IUnion at runtime; this is verified with a Native AOT union repro.")]
    public static bool IsUnionType(Type type) => type.GetInterface(UnionInterfaceName) is not null;

    // AOT can trim this interface when only runtime reflection discovers it.
    // Preserve its accessor even though this assembly cannot reference .NET 11's IUnion.
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "IUnion is preserved by DynamicDependency and verified with a Native AOT union repro.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "IUnion.Value is preserved by DynamicDependency and verified with a Native AOT union repro.")]
    [UnconditionalSuppressMessage("Trimming", "IL2036", Justification = "IUnion does not exist before .NET 11; the unresolved dependency is expected on older AOT runtimes.")]
#if !NETSTANDARD2_0
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, UnionInterfaceName, "System.Private.CoreLib")]
#endif
    public static object? Unwrap(object? result)
    {
        while (result is not null)
        {
            PropertyInfo? valueProperty = s_accessors.GetValue(result.GetType(), static type =>
            {
                Type? unionInterface = type.GetInterface(UnionInterfaceName);
                return new UnionValueAccessor(unionInterface?.GetProperty("Value"));
            }).ValueProperty;

            if (valueProperty is null)
            {
                return result;
            }

            result = valueProperty.GetValue(result);
        }

        return null;
    }

    private sealed class UnionValueAccessor(PropertyInfo? valueProperty)
    {
        public PropertyInfo? ValueProperty { get; } = valueProperty;
    }
}
