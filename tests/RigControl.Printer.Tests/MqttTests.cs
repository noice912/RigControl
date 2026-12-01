using System.Text;

namespace RigControl.Printer.Tests;

/// <summary>Hands out one byte per read, the way a slow network can.</summary>
internal sealed class TrickleStream : MemoryStream
{
    public TrickleStream(byte[] data) : base(data)
    {
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
}

public class MqttTests
{
    [Fact]
    public void Connect_is_a_3_1_1_sign_in_with_name_and_password()
    {
        var packet = Mqtt.Connect("id", "bblp", "code1234", 60);

        Assert.Equal(0x10, packet[0]);
        Assert.Equal(packet.Length - 2, packet[1]);
        Assert.Equal(new byte[] { 0, 4, (byte)'M', (byte)'Q', (byte)'T', (byte)'T', 4, 0xC2, 0, 60 }, packet[2..12]);
        var rest = Encoding.ASCII.GetString(packet, 12, packet.Length - 12);
        Assert.Equal("\0\u0002id\0\u0004bblp\0\bcode1234", rest);
    }

    [Fact]
    public void Subscribe_asks_for_one_topic_at_quality_0()
    {
        var packet = Mqtt.Subscribe(1, "device/X/report");
        Assert.Equal(0x82, packet[0]);
        Assert.Equal(new byte[] { 0, 1, 0, 15 }, packet[2..6]);
        Assert.Equal(0, packet[^1]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(20000)]
    [InlineData(300000)]
    public async Task A_published_packet_reads_back_whole_whatever_its_size(int size)
    {
        var payload = Enumerable.Range(0, size).Select(i => (byte)('a' + i % 26)).ToArray();
        var bytes = Mqtt.Publish("device/X/request", payload);

        var packet = await Mqtt.ReadAsync(new TrickleStream(bytes), CancellationToken.None);

        Assert.True(packet.TryReadPublish(out var topic, out var read));
        Assert.Equal("device/X/request", topic);
        Assert.Equal(payload, read.ToArray());
    }

    [Fact]
    public async Task Packets_are_read_one_after_another()
    {
        var bytes = Mqtt.PingRequest().Concat(Mqtt.Publish("t", Encoding.UTF8.GetBytes("hello"))).ToArray();
        var stream = new MemoryStream(bytes);

        var ping = await Mqtt.ReadAsync(stream, CancellationToken.None);
        var publish = await Mqtt.ReadAsync(stream, CancellationToken.None);

        Assert.Equal(12, ping.Type);
        Assert.False(ping.TryReadPublish(out _, out _));
        Assert.True(publish.TryReadPublish(out _, out var payload));
        Assert.Equal("hello", Encoding.UTF8.GetString(payload.Span));
    }

    [Fact]
    public async Task A_publish_with_a_packet_id_skips_it()
    {
        // quality of service 1: flags 0b0010, then topic "t", packet id 0x0007, payload "x"
        var stream = new MemoryStream(new byte[] { 0x32, 6, 0, 1, (byte)'t', 0, 7, (byte)'x' });
        var packet = await Mqtt.ReadAsync(stream, CancellationToken.None);
        Assert.True(packet.TryReadPublish(out var topic, out var payload));
        Assert.Equal("t", topic);
        Assert.Equal("x", Encoding.UTF8.GetString(payload.Span));
    }

    [Fact]
    public async Task A_cut_off_packet_is_not_a_publish()
    {
        // says the topic is 200 bytes long but holds 1
        var stream = new MemoryStream(new byte[] { 0x30, 3, 0, 200, (byte)'t' });
        var packet = await Mqtt.ReadAsync(stream, CancellationToken.None);
        Assert.False(packet.TryReadPublish(out _, out _));
    }

    [Fact]
    public async Task A_closed_connection_ends_the_read()
    {
        await Assert.ThrowsAsync<EndOfStreamException>(() => Mqtt.ReadAsync(new MemoryStream(new byte[] { 0x30, 10, 1 }), CancellationToken.None));
        await Assert.ThrowsAsync<EndOfStreamException>(() => Mqtt.ReadAsync(new MemoryStream(), CancellationToken.None));
    }

    [Fact]
    public async Task A_length_no_printer_would_send_is_refused_before_any_memory_is_taken()
    {
        // 0xFF 0xFF 0xFF 0x7F = 268 435 455 bytes
        var huge = new MemoryStream(new byte[] { 0x30, 0xFF, 0xFF, 0xFF, 0x7F });
        await Assert.ThrowsAsync<InvalidDataException>(() => Mqtt.ReadAsync(huge, CancellationToken.None));
        // a fifth length byte is not MQTT at all
        var endless = new MemoryStream(new byte[] { 0x30, 0xFF, 0xFF, 0xFF, 0xFF, 0x01 });
        await Assert.ThrowsAsync<InvalidDataException>(() => Mqtt.ReadAsync(endless, CancellationToken.None));
    }
}

public class PrinterAddressTests
{
    [Theory]
    [InlineData("192.168.1.100")]
    [InlineData(" 192.168.1.100 ")]
    [InlineData("172.16.0.9")]
    [InlineData("172.31.255.254")]
    [InlineData("169.254.10.10")]
    public void Addresses_on_a_home_or_office_network_are_accepted(string text)
    {
        Assert.True(PrinterAddress.TryParse(text, out var address));
        Assert.Equal(text.Trim(), address.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("8.8.8.8")]            // the internet
    [InlineData("172.32.0.1")]         // just outside the private range
    [InlineData("127.0.0.1")]          // this PC
    [InlineData("printer.local")]      // a name: never looked up
    [InlineData("example.com")]
    [InlineData("10.1")]               // short forms
    [InlineData("0x0A.0.0.1")]
    [InlineData("10.0.0.256")]
    [InlineData("192.168.1.100:8883")]
    [InlineData("192.168.1.100/24")]
    [InlineData("fe80::1")]
    public void Anything_else_is_refused(string? text)
    {
        Assert.False(PrinterAddress.TryParse(text, out _));
    }
}
