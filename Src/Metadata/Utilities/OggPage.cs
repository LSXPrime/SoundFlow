namespace SoundFlow.Metadata.Utilities;

/// <summary>
/// A single page of an Ogg file. The segment table is kept as it was read, so that a page holding
/// only a part of a packet can be written back without changing that packet.
/// </summary>
internal sealed class OggPage
{
    private const string CapturePattern = "OggS";
    private const int HeaderSize = 27;
    private const int MaxSegments = 255;
    private const byte ContinuedFlag = 0x01;
    private const byte FirstPageFlag = 0x02;

    public byte Version { get; private init; }
    public byte HeaderType { get; private init; }
    public long GranulePosition { get; private init; }
    public uint SerialNumber { get; private init; }
    public uint SequenceNumber { get; set; }
    public byte[] SegmentTable { get; private init; } = [];
    public byte[] Body { get; private init; } = [];

    /// <summary>
    /// Gets a value indicating whether a logical stream starts with this page.
    /// </summary>
    public bool IsFirstPage => (HeaderType & FirstPageFlag) != 0;

    /// <summary>
    /// Reads the next page from the stream, skipping any data in front of it.
    /// </summary>
    /// <returns>The page, or null if there are no more pages.</returns>
    /// <exception cref="EndOfStreamException">The page is truncated.</exception>
    public static async Task<OggPage?> ReadAsync(Stream stream)
    {
        var header = new byte[HeaderSize];
        var matched = 0;
        while (matched < CapturePattern.Length)
        {
            if (await stream.ReadAsync(header.AsMemory(0, 1)) == 0) return null;

            if (header[0] == CapturePattern[matched]) matched++;
            else matched = header[0] == CapturePattern[0] ? 1 : 0;
        }

        await stream.ReadExactlyAsync(header.AsMemory(CapturePattern.Length));

        var segmentTable = new byte[header[26]];
        await stream.ReadExactlyAsync(segmentTable);

        var body = new byte[segmentTable.Sum(length => length)];
        await stream.ReadExactlyAsync(body);

        return new OggPage
        {
            Version = header[4],
            HeaderType = header[5],
            GranulePosition = BitConverter.ToInt64(header, 6),
            SerialNumber = BitConverter.ToUInt32(header, 14),
            SequenceNumber = BitConverter.ToUInt32(header, 18),
            SegmentTable = segmentTable,
            Body = body
        };
    }

    /// <summary>
    /// Creates the pages for the given header packets. Packets that do not fit continue on the next page.
    /// </summary>
    public static List<OggPage> FromPackets(IEnumerable<byte[]> packets, uint serialNumber, uint sequenceNumber)
    {
        var segments = new List<byte>();
        using var data = new MemoryStream();
        foreach (var packet in packets)
        {
            // A packet ends with the first segment shorter than 255 bytes, which can be an empty one.
            segments.AddRange(Enumerable.Repeat(byte.MaxValue, packet.Length / 255));
            segments.Add((byte)(packet.Length % 255));
            data.Write(packet);
        }

        data.Position = 0;
        var pages = new List<OggPage>();
        for (var start = 0; start < segments.Count; start += MaxSegments)
        {
            var segmentTable = segments.Skip(start).Take(MaxSegments).ToArray();
            var body = new byte[segmentTable.Sum(length => length)];
            data.ReadExactly(body);

            pages.Add(new OggPage
            {
                HeaderType = start > 0 && segments[start - 1] == 255 ? ContinuedFlag : (byte)0,
                GranulePosition = segmentTable.All(length => length == 255) ? -1 : 0, // -1: no packet ends on this page.
                SerialNumber = serialNumber,
                SequenceNumber = sequenceNumber + (uint)pages.Count,
                SegmentTable = segmentTable,
                Body = body
            });
        }

        return pages;
    }

    /// <summary>
    /// Adds the packets that end on this page to the list, until the list holds the given number of packets.
    /// </summary>
    /// <param name="packets">The list that receives the complete packets.</param>
    /// <param name="pending">Holds the start of a packet that continues on the next page.</param>
    /// <param name="maxPackets">The number of packets to stop at.</param>
    /// <returns>The number of segments that were read.</returns>
    public int CollectPackets(List<byte[]> packets, MemoryStream pending, int maxPackets)
    {
        var position = 0;
        var segment = 0;
        while (segment < SegmentTable.Length && packets.Count < maxPackets)
        {
            var length = SegmentTable[segment++];
            pending.Write(Body, position, length);
            position += length;
            if (length == 255) continue; // The packet goes on in the next segment.

            packets.Add(pending.ToArray());
            pending.SetLength(0);
        }

        return segment;
    }

    /// <summary>
    /// Creates a copy of the page without its first segments.
    /// </summary>
    public OggPage SkipSegments(int count) => new()
    {
        Version = Version,
        HeaderType = (byte)(HeaderType & ~ContinuedFlag),
        GranulePosition = GranulePosition,
        SerialNumber = SerialNumber,
        SequenceNumber = SequenceNumber,
        SegmentTable = SegmentTable[count..],
        Body = Body[SegmentTable.Take(count).Sum(length => length)..]
    };

    /// <summary>
    /// Serializes the page and calculates its checksum.
    /// </summary>
    public byte[] ToByteArray()
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);
        writer.Write("OggS"u8);
        writer.Write(Version);
        writer.Write(HeaderType);
        writer.Write(GranulePosition);
        writer.Write(SerialNumber);
        writer.Write(SequenceNumber);
        writer.Write(0u); // Checksum, calculated with this field set to zero.
        writer.Write((byte)SegmentTable.Length);
        writer.Write(SegmentTable);
        writer.Write(Body);

        var pageBytes = ms.ToArray();
        BitConverter.GetBytes(OggCrc.Calculate(pageBytes, 0, pageBytes.Length)).CopyTo(pageBytes, 22);
        return pageBytes;
    }
}