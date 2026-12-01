using System.Net;
using System.Net.Sockets;

namespace RigControl.Printer;

/// <summary>
/// The address of a printer on the user's own network. Only a typed IPv4 address in a home or office range is
/// accepted, never a name and never an address on the internet, so an access code can only ever go to a device
/// on the local network.
/// </summary>
internal static class PrinterAddress
{
    public static bool TryParse(string? text, out IPAddress address)
    {
        address = IPAddress.None;
        var t = (text ?? "").Trim();
        // Four plain numbers only: IPAddress.Parse alone would also take "10.1" or hexadecimal forms.
        var parts = t.Split('.');
        if (parts.Length != 4) return false;
        var bytes = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            var p = parts[i];
            if (p.Length is 0 or > 3 || !p.All(char.IsAsciiDigit) || !byte.TryParse(p, out bytes[i])) return false;
        }
        var parsed = new IPAddress(bytes);
        if (parsed.AddressFamily != AddressFamily.InterNetwork || !IsLocalNetwork(bytes)) return false;
        address = parsed;
        return true;
    }

    private static bool IsLocalNetwork(byte[] b) =>
        b[0] == 10
        || (b[0] == 172 && b[1] is >= 16 and <= 31)
        || (b[0] == 192 && b[1] == 168)
        || (b[0] == 169 && b[1] == 254);
}
