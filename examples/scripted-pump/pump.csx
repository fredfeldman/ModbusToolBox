// Profile script for pump.json (PLAN.md §3.3): behaviour the declarative profile can't express.
// The members of ScriptDevice (Get, Set, OnWrite, Every, OnRequest, …) are used directly.
// This top-level code runs once when the device starts, after the start values are set.

// Run hours count up 0.01 h every 36 s while the pump runs.
Every(36_000, () =>
{
    if (Get("Running") == 1) Set("RunHours", Get("RunHours") + 0.01);
});

// Settings unlock: write 0x55AA, then 0xAA55 within 2 s, to the Unlock register.
double firstKeyAt = -1;
OnWrite("Unlock", key =>
{
    if (key == 0x55AA) firstKeyAt = T;
    else if (key == 0xAA55 && firstKeyAt >= 0 && T - firstKeyAt <= 2)
    {
        Set("Locked", 0);
        Log("Settings unlocked.");
    }
    else firstKeyAt = -1;
    Set("Unlock", 0);
});

OnRequest(r =>
{
    // Vendor function code 0x41: run hours as a 32-bit count of 0.01 h.
    if (r.Function == 0x41)
    {
        var n = (uint)Math.Round(Get("RunHours") * 100);
        return ScriptReply.Pdu(0x41, 4, (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n);
    }

    // MaxSpeed can only be written once the settings are unlocked.
    if (r.IsWrite && r.Table == DataTable.HoldingRegisters && r.Address <= 20 && r.Address + r.Count > 20 && Get("Locked") == 1)
        return ScriptReply.Exception(ExceptionCode.IllegalDataAddress);

    return null; // everything else as the profile says
});

// The lock comes back after a power cycle.
OnPowerCycle(() => Set("Locked", 1));
