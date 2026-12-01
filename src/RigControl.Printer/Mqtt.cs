using System.Text;

namespace RigControl.Printer;

/// <summary>One MQTT packet as it came off the wire: its type (upper four bits), flags (lower four) and the rest.</summary>
internal readonly record struct MqttPacket(int Type, int Flags, byte[] Body)
{
    public const int ConnAck = 2;
    public const int Publish = 3;

    /// <summary>Reads a PUBLISH packet's topic and payload. False when the packet is something else or is cut short.</summary>
    public bool TryReadPublish(out string topic, out ReadOnlyMemory<byte> payload)
    {
        topic = "";
        payload = default;
        if (Type != Publish || Body.Length < 2) return false;
        var topicLength = (Body[0] << 8) | Body[1];
        var offset = 2 + topicLength;
        if (offset > Body.Length) return false;
        // Quality of service 1 and 2 carry a packet id after the topic. The printer sends 0; this is for safety.
        if (((Flags >> 1) & 3) > 0) offset += 2;
        if (offset > Body.Length) return false;
        topic = Encoding.UTF8.GetString(Body, 2, topicLength);
        payload = Body.AsMemory(offset);
        return true;
    }
}

/// <summary>
/// The few parts of MQTT 3.1.1 a Bambu printer needs: sign in, subscribe, publish and read, all at quality of
/// service 0. Written here so the app needs no extra library for it.
/// </summary>
internal static class Mqtt
{
    /// <summary>A full printer report is about 12 kB. Anything far beyond that is not a printer talking.</summary>
    public const int MaxPacketBytes = 4 * 1024 * 1024;

    public static byte[] Connect(string clientId, string user, string password, ushort keepAliveSeconds)
    {
        var body = new List<byte>(64);
        AddString(body, "MQTT");
        body.Add(4);       // protocol level: 3.1.1
        body.Add(0xC2);    // user name + password + clean session
        body.Add((byte)(keepAliveSeconds >> 8));
        body.Add((byte)(keepAliveSeconds & 0xFF));
        AddString(body, clientId);
        AddString(body, user);
        AddString(body, password);
        return Packet(0x10, body);
    }

    public static byte[] Subscribe(ushort packetId, string topic)
    {
        var body = new List<byte>(topic.Length + 8) { (byte)(packetId >> 8), (byte)(packetId & 0xFF) };
        AddString(body, topic);
        body.Add(0);       // quality of service 0
        return Packet(0x82, body);
    }

    public static byte[] Publish(string topic, ReadOnlySpan<byte> payload)
    {
        var body = new List<byte>(topic.Length + payload.Length + 4);
        AddString(body, topic);
        body.AddRange(payload);
        return Packet(0x30, body);
    }

    public static byte[] PingRequest() => new byte[] { 0xC0, 0x00 };

    public static byte[] Disconnect() => new byte[] { 0xE0, 0x00 };

    /// <summary>
    /// Reads one whole packet. Throws <see cref="EndOfStreamException"/> when the other side closed, and
    /// <see cref="InvalidDataException"/> for a length no printer would send.
    /// </summary>
    public static async Task<MqttPacket> ReadAsync(Stream stream, CancellationToken ct)
    {
        var one = new byte[1];
        await stream.ReadExactlyAsync(one, ct).ConfigureAwait(false);
        var first = one[0];

        var length = 0;
        var shift = 0;
        while (true)
        {
            await stream.ReadExactlyAsync(one, ct).ConfigureAwait(false);
            length |= (one[0] & 0x7F) << shift;
            if ((one[0] & 0x80) == 0) break;
            shift += 7;
            if (shift > 21) throw new InvalidDataException("The packet's length is not valid.");
        }
        if (length > MaxPacketBytes) throw new InvalidDataException("The packet is larger than a printer would send.");

        var body = length == 0 ? Array.Empty<byte>() : new byte[length];
        if (length > 0) await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return new MqttPacket(first >> 4, first & 0x0F, body);
    }

    private static byte[] Packet(byte first, List<byte> body)
    {
        var packet = new List<byte>(body.Count + 5) { first };
        var n = body.Count;
        do
        {
            var digit = n % 128;
            n /= 128;
            if (n > 0) digit |= 0x80;
            packet.Add((byte)digit);
        } while (n > 0);
        packet.AddRange(body);
        return packet.ToArray();
    }

    private static void AddString(List<byte> list, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > ushort.MaxValue) throw new ArgumentException("Text is too long for MQTT.", nameof(text));
        list.Add((byte)(bytes.Length >> 8));
        list.Add((byte)(bytes.Length & 0xFF));
        list.AddRange(bytes);
    }
}
