using System.Text;
using SoundFlow.Metadata.Abstracts;
using SoundFlow.Metadata.Models;
using SoundFlow.Metadata.Utilities;
using SoundFlow.Metadata.Writers.Tags;
using SoundFlow.Structs;

namespace SoundFlow.Metadata.Writers.Format;

internal class OggWriter : ISoundFormatWriter
{
    public async Task<Result> RemoveTagsAsync(string sourcePath, string destinationPath)
    {
        // The comment header is mandatory in Vorbis and Opus streams, so it stays without any entries.
        return await ProcessOggFileAsync(sourcePath, destinationPath, new SoundTags());
    }

    public async Task<Result> WriteTagsAsync(string sourcePath, string destinationPath, SoundTags tags)
    {
        return await ProcessOggFileAsync(sourcePath, destinationPath, tags);
    }

    private static async Task<Result> ProcessOggFileAsync(string sourcePath, string destinationPath, SoundTags tags)
    {
        try
        {
            await using var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read);
            await using var destStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write);

            var firstPage = await OggPage.ReadAsync(sourceStream);
            if (firstPage == null)
                return new HeaderNotFoundError("Ogg Page");

            var packets = new List<byte[]>();
            using var pending = new MemoryStream();
            firstPage.CollectPackets(packets, pending, int.MaxValue);

            var isVorbis = packets.Count == 1 && StartsWith(packets[0], "\u0001vorbis");
            var isOpus = packets.Count == 1 && StartsWith(packets[0], "OpusHead");
            if (!isVorbis && !isOpus)
                return new UnsupportedFormatError("Ogg stream is not a supported Vorbis or Opus stream.");

            await destStream.WriteAsync(firstPage.ToByteArray());

            // Vorbis has an identification, a comment and a setup header. Opus has no setup header.
            var headerPacketCount = isVorbis ? 3 : 2;
            uint headerPageCount = 1;
            OggPage? firstAudioPage = null;
            while (packets.Count < headerPacketCount)
            {
                var page = await OggPage.ReadAsync(sourceStream);
                if (page == null)
                    return new CorruptChunkError("Ogg Stream", "The header packets are incomplete.");

                if (page.SerialNumber != firstPage.SerialNumber)
                {
                    // This page belongs to another stream in the same file.
                    await destStream.WriteAsync(page.ToByteArray());
                    continue;
                }

                var segmentCount = page.CollectPackets(packets, pending, headerPacketCount);
                if (segmentCount == page.SegmentTable.Length) headerPageCount++;
                else firstAudioPage = page.SkipSegments(segmentCount); // Some files start the audio on this page.
            }

            if (!StartsWith(packets[1], isVorbis ? "\u0003vorbis" : "OpusTags"))
                return new CorruptChunkError("Ogg Stream", "Could not find the comment header.");

            packets[1] = BuildCommentPacket(tags, isVorbis);
            var headerPages = OggPage.FromPackets(packets.Skip(1), firstPage.SerialNumber, firstPage.SequenceNumber + 1);
            foreach (var headerPage in headerPages)
                await destStream.WriteAsync(headerPage.ToByteArray());

            // The audio pages are copied as they are, only their numbers move with the size of the headers.
            var sequenceShift = (uint)headerPages.Count + 1 - headerPageCount;
            while ((firstAudioPage ?? await OggPage.ReadAsync(sourceStream)) is { } page)
            {
                firstAudioPage = null;
                if (page.SerialNumber == firstPage.SerialNumber)
                {
                    if (page.IsFirstPage) sequenceShift = 0; // A chained stream has its own numbers.
                    page.SequenceNumber += sequenceShift;
                }

                await destStream.WriteAsync(page.ToByteArray());
            }

            return Result.Ok();
        }
        catch (EndOfStreamException ex)
        {
            return new CorruptChunkError("Ogg Page", "Page is truncated or a segment is incorrect.", ex);
        }
        catch (Exception ex)
        {
            return new Error("An unexpected error occurred while processing the Ogg file.", ex);
        }
    }

    private static byte[] BuildCommentPacket(SoundTags tags, bool isVorbis)
    {
        var comments = VorbisCommentBuilder.Build(tags);

        // Unlike Opus and FLAC, Vorbis ends the comment header with a framing bit.
        return isVorbis
            ? [.. "\u0003vorbis"u8, .. comments, 0x01]
            : [.. "OpusTags"u8, .. comments];
    }

    private static bool StartsWith(byte[] packet, string signature) =>
        packet.Length >= signature.Length && Encoding.ASCII.GetString(packet, 0, signature.Length) == signature;
}