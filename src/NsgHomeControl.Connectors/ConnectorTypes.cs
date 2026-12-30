using NsgHomeControl.Connectors.Demo;
using NsgHomeControl.Connectors.Tahoma;
using NsgHomeControl.Connectors.Toshiba;

namespace NsgHomeControl.Connectors;

/// <summary>Every kind of system nsgHomeControl can connect. A new brand is a new class and a new line here.</summary>
public static class ConnectorTypes
{
    public static readonly IReadOnlyList<ConnectorType> All = [TahomaConnector.Type, ToshibaConnector.Type, DemoConnector.Type];
}
