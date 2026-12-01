namespace ModbusToolBox.Framing;

/// <summary>
/// RTU character timing [MB-SL] (RTU framing): a frame ends after 3.5 character times of silence,
/// and a gap longer than 1.5 character times inside a frame makes it invalid. Above 19200 baud the
/// spec recommends fixed values of 750 µs (t1.5) and 1750 µs (t3.5).
/// All times are microseconds.
/// </summary>
public sealed record SerialTiming(double CharacterTimeUs, double T15Us, double T35Us)
{
    /// <summary>RTU characters are 11 bits: start + 8 data + parity (or a second stop bit) + stop.</summary>
    public const int RtuBitsPerCharacter = 11;

    /// <summary>ASCII characters are 10 bits: start + 7 data + parity + stop (or 7N2).</summary>
    public const int AsciiBitsPerCharacter = 10;

    public static SerialTiming ForBaudRate(int baudRate, int bitsPerCharacter = RtuBitsPerCharacter, bool useFixedAbove19200 = true)
    {
        if (baudRate <= 0) throw new ArgumentOutOfRangeException(nameof(baudRate));
        var charUs = bitsPerCharacter * 1_000_000.0 / baudRate;
        if (useFixedAbove19200 && baudRate > 19200)
            return new SerialTiming(charUs, 750, 1750);
        return new SerialTiming(charUs, 1.5 * charUs, 3.5 * charUs);
    }

    /// <summary>Time to transmit <paramref name="characters"/> characters.</summary>
    public double TransmitTimeUs(int characters) => characters * CharacterTimeUs;
}
