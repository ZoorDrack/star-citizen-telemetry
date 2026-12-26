using System.Security.Cryptography;
using Google.Protobuf;
using ZstdSharp;
using Wire = Relay.Ingest.V1;

namespace Relay;

internal sealed class RelayPacket
{
    private static readonly ByteString Schema = SchemaDigest();
    internal const int MaxBody = 4 * 1024 * 1024;
    public bool Oversize { get; }
    public string Stream { get; }
    public long Number { get; }
    public byte[] Bytes { get; }
    public string Sha256 { get; }

    private static ByteString SchemaDigest()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in new[] { "api.proto", "types.proto" })
        {
            using var input = typeof(RelayPacket).Assembly.GetManifestResourceStream("Relay.SDK." + file)!;
            using var data = new MemoryStream();
            input.CopyTo(data);
            hash.AppendData(data.GetBuffer(), 0, (int)data.Length);
        }
        return ByteString.CopyFrom(hash.GetHashAndReset());
    }

    public static Wire.Batch Create(string stream, long number, bool demo)
    {
        var batch = new Wire.Batch
        {
            FormatVersion = 1,
            StreamId = stream,
            BatchNo = number,
            DesktopVersion = (demo ? "relay-windows-demo/" : "relay-windows/") +
                typeof(RelayPacket).Assembly.GetName().Version,
            SchemaSha256 = Schema
        };
        if (demo) batch.GameBuild = "SYNTHETIC";
        return batch;
    }

    public RelayPacket(Wire.Batch batch, Compressor compressor)
    {
        Stream = batch.StreamId;
        Number = batch.BatchNo;
        var bytes = batch.CalculateSize() <= GameUpload.MaxDecoded
            ? compressor.Wrap(batch.ToByteArray()) : default;
        if (bytes.IsEmpty || bytes.Length > MaxBody)
        {
            // GameUpload isolates large frames. Never discard an adjacent sample.
            var sample = batch.Samples.Single();
            if (sample.PayloadCase != Wire.Sample.PayloadOneofCase.GameFrame) throw new InvalidDataException();
            Oversize = true;
            var loss = Create(Stream, Number, demo: false);
            loss.FinalBatch = batch.FinalBatch;
            loss.Samples.Add(new Wire.Sample
            {
                CapturedUnixMs = sample.CapturedUnixMs,
                Gap = new Wire.Gap { Reason = Wire.Gap.Types.Reason.Oversize,
                    LostSamples = 1, EndUnixMs = sample.CapturedUnixMs }
            });
            bytes = compressor.Wrap(loss.ToByteArray());
        }
        Bytes = bytes.ToArray();
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(Bytes));
    }
}
