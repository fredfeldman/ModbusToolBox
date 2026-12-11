using ModbusToolBox.Engine.Emulation;

namespace ModbusToolBox.App.ViewModels;

/// <summary>
/// Starts devices whose profiles may have C# scripts: a script that isn't trusted yet is put to the person
/// (<paramref name="allow"/>) and, when allowed, trusted for the rest of the session and the start retried.
/// </summary>
internal static class ScriptTrust
{
    private const int MaxQuestions = 16;

    public static async Task<T> RunAsync<T>(Func<Task<T>> start, Func<string, bool>? allow)
    {
        for (var asked = 0; ; asked++)
        {
            try
            {
                return await start();
            }
            catch (DeviceScriptException ex) when (ex.NotTrusted && asked < MaxQuestions)
            {
                Decide(ex, allow);
            }
        }
    }

    public static T Run<T>(Func<T> start, Func<string, bool>? allow)
    {
        for (var asked = 0; ; asked++)
        {
            try
            {
                return start();
            }
            catch (DeviceScriptException ex) when (ex.NotTrusted && asked < MaxQuestions)
            {
                Decide(ex, allow);
            }
        }
    }

    private static void Decide(DeviceScriptException ex, Func<string, bool>? allow)
    {
        if (allow?.Invoke(ex.Path) != true)
            throw new DeviceScriptException($"The C# script {ex.Path} wasn't allowed to run.", ex.Path, notTrusted: true, ex);
        DeviceScripts.Trust(ex.Path);
    }
}
