using System.ComponentModel;

namespace MBL.ConfigurationScopedService;

[AttributeUsage(AttributeTargets.Interface, AllowMultiple = false, Inherited = false)]
public sealed class ConfigurationScopedProxyAttribute : Attribute
{
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ConfigurationScopedProxyAttribute<T> : Attribute
{
    public bool ForwardExtensions { get; set; } = true;
}

[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
public sealed class ConfigurationScopedProxyTypeAttribute(Type serviceType, Type proxyType) : Attribute
{
    public Type ServiceType { get; } = serviceType;

    public Type ProxyType { get; } = proxyType;
}
