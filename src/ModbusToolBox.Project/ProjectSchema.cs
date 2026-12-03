using ModbusToolBox.Engine.Emulation;

namespace ModbusToolBox.Project;

/// <summary>The JSON Schema of project files, generated from the classes like the profile and plant schemas.</summary>
public static class ProjectSchema
{
    public static string Project() => ProfileSchema.Generate(typeof(ProjectFile), "Modbus Tool Box project",
        $"Connections, devices with profile tag maps, poll groups, simulator, emulation, test and monitor setups and log settings; " +
        $"open it in the app or use it with 'mbtb … --project'. Schema version {ProjectFile.CurrentSchemaVersion}.");
}
