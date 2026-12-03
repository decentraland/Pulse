namespace Pulse.Peers;

internal static class EthereumAddress
{
    internal static bool IsValid(string value)
    {
        if (value.Length != 42 || !value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (char character in value.AsSpan(2))
            if (!char.IsAsciiHexDigit(character)) return false;
        return true;
    }
}
