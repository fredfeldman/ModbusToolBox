using ModbusToolBox.Cli;

// Monitor output uses arrows and µ; the Windows console's legacy code page can't show them.
Console.OutputEncoding = System.Text.Encoding.UTF8;
return await CliApp.RunAsync(args, Console.Out);
