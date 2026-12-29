using NsgHome.Connectors.Demo;
using NsgHome.Connectors.Tahoma;
using NsgHome.Connectors.Toshiba;

namespace NsgHome.Connectors;

/// <summary>Every kind of system nsgHome can connect. A new brand is a new class and a new line here.</summary>
public static class ConnectorTypes
{
    public static readonly IReadOnlyList<ConnectorType> All = [TahomaConnector.Type, ToshibaConnector.Type, DemoConnector.Type];
}
