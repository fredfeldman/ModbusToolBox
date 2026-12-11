using System.Runtime.CompilerServices;

namespace ModbusToolBox.Engine.Tests;

internal static class ScriptingSetup
{
    /// <summary>Profile scripts compile with Roslyn, as in the CLI and the app.</summary>
    [ModuleInitializer]
    internal static void Register() => Scripting.CSharpDeviceScripts.Register();
}
