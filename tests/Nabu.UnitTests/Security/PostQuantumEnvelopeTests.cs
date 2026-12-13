using System.Security.Cryptography;
using Nabu.Infrastructure.Security;
using static Nabu.UnitTests.Security.PostQuantumTestSupport;

namespace Nabu.UnitTests.Security;

/// <summary>SEC-10, NFR-09 (ADR 0087): the hybrid post-quantum envelope (ML-KEM-768, HKDF-SHA256, AES-256-GCM).</summary>
public sealed class PostQuantumEnvelopeTests
{
    private static readonly byte[] Secret = "NFR-09 a screenshot of the payroll system"u8.ToArray();
    private static readonly byte[] AdditionalKey = RandomNumberGenerator.GetBytes(32);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PostQuantumEnvelopeContext Context(string purpose = "Nabu.Tests", string associatedData = "blob/a", byte[]? additionalKey = null) =>
        new(purpose) { AssociatedData = System.Text.Encoding.UTF8.GetBytes(associatedData), AdditionalKey = additionalKey ?? AdditionalKey };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1000)]
    [InlineData(200_000)]
    public void Seals_and_opens_with_the_documented_layout(int size)
    {
        using var key = NewKey();
        var plaintext = RandomNumberGenerator.GetBytes(size);

        var envelope = PostQuantumEnvelope.Seal(key, plaintext, Context());

        envelope.Should().HaveCount(1124 + size);
        envelope.Take(4).Should().Equal("NPQE"u8.ToArray());
        envelope[4].Should().Be(1, "version 1");
        envelope[5].Should().Be(2, "ML-KEM-768");
        envelope[6].Should().Be(1, "an additional key is mixed in, one-shot");
        envelope[7].Should().Be(0);
        PostQuantumEnvelope.Open(key, envelope, Context()).Should().Equal(plaintext);
    }

    [Fact]
    public void Works_without_an_additional_key_and_hides_the_plaintext()
    {
        using var key = NewKey();
        var context = new PostQuantumEnvelopeContext("Nabu.Tests");

        var envelope = PostQuantumEnvelope.Seal(key, Secret, context);

        envelope[6].Should().Be(0);
        envelope.AsSpan().IndexOf(Secret).Should().Be(-1);
        PostQuantumEnvelope.Open(key, envelope, context).Should().Equal(Secret);
    }

    [Fact]
    public void Sealing_twice_gives_different_envelopes()
    {
        using var key = NewKey();
        PostQuantumEnvelope.Seal(key, Secret, Context()).Should().NotEqual(PostQuantumEnvelope.Seal(key, Secret, Context()));
    }

    [Fact]
    public void The_public_key_alone_can_seal()
    {
        using var key = NewKey();
        using var publicKey = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, key.ExportEncapsulationKey());

        var envelope = PostQuantumEnvelope.Seal(publicKey, Secret, Context());

        PostQuantumEnvelope.Open(key, envelope, Context()).Should().Equal(Secret);
        var openWithPublicKey = () => PostQuantumEnvelope.Open(publicKey, envelope, Context());
        openWithPublicKey.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void Any_changed_byte_is_detected()
    {
        using var key = NewKey();
        var envelope = PostQuantumEnvelope.Seal(key, Secret, Context());

        for (var i = 0; i < envelope.Length; i++)
        {
            var tampered = envelope.ToArray();
            tampered[i] ^= 0x01;
            var open = () => PostQuantumEnvelope.Open(key, tampered, Context());
            open.Should().Throw<CryptographicException>($"byte {i} was changed");
        }
    }

    [Fact]
    public void A_shortened_or_lengthened_envelope_is_refused()
    {
        using var key = NewKey();
        var envelope = PostQuantumEnvelope.Seal(key, Secret, Context());

        foreach (var length in new[] { 0, 3, 1095, 1123, envelope.Length - 1 })
        {
            var open = () => PostQuantumEnvelope.Open(key, envelope.AsSpan(0, length), Context());
            open.Should().Throw<CryptographicException>($"{length} bytes");
        }

        var longer = () => PostQuantumEnvelope.Open(key, [.. envelope, 0], Context());
        longer.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void Another_private_key_cannot_open_it()
    {
        using var key = NewKey();
        using var other = NewKey();
        var envelope = PostQuantumEnvelope.Seal(key, Secret, Context());

        var open = () => PostQuantumEnvelope.Open(other, envelope, Context());
        open.Should().Throw<CryptographicException>().WithMessage("*failed integrity verification*");
    }

    [Fact]
    public void The_purpose_the_associated_data_and_the_additional_key_are_all_bound_in()
    {
        using var key = NewKey();
        var envelope = PostQuantumEnvelope.Seal(key, Secret, Context());

        var otherPurpose = () => PostQuantumEnvelope.Open(key, envelope, Context(purpose: "Nabu.Other"));
        var otherData = () => PostQuantumEnvelope.Open(key, envelope, Context(associatedData: "blob/b"));
        var otherKey = () => PostQuantumEnvelope.Open(key, envelope, Context(additionalKey: RandomNumberGenerator.GetBytes(32)));
        var noKey = () => PostQuantumEnvelope.Open(key, envelope, new PostQuantumEnvelopeContext("Nabu.Tests") { AssociatedData = "blob/a"u8.ToArray() });

        otherPurpose.Should().Throw<CryptographicException>();
        otherData.Should().Throw<CryptographicException>();
        otherKey.Should().Throw<CryptographicException>();
        noKey.Should().Throw<CryptographicException>().WithMessage("*sealed with an additional key*");
    }

    [Fact]
    public void An_envelope_without_the_additional_key_is_refused_where_one_is_expected()
    {
        // Anyone with the public key could make one, so accepting it would let them forge data.
        using var key = NewKey();
        var forged = PostQuantumEnvelope.Seal(key, Secret, new PostQuantumEnvelopeContext("Nabu.Tests") { AssociatedData = "blob/a"u8.ToArray() });

        var open = () => PostQuantumEnvelope.Open(key, forged, Context());
        open.Should().Throw<CryptographicException>().WithMessage("*without the additional key*");
    }

    [Fact]
    public void Another_parameter_set_is_refused()
    {
        RequireMlKem();
        using var small = MLKem.GenerateKey(MLKemAlgorithm.MLKem512);

        var seal = () => PostQuantumEnvelope.Seal(small, Secret, Context());
        seal.Should().Throw<ArgumentException>().WithMessage("*ML-KEM-512*ML-KEM-768*");
    }

    [Theory]
    [InlineData(0, 16)]
    [InlineData(1, 16)]
    [InlineData(15, 16)]
    [InlineData(16, 16)]
    [InlineData(17, 16)]
    [InlineData(48, 16)]
    [InlineData(100, 16)]
    [InlineData(300_000, PostQuantumEnvelope.DefaultChunkSize)]
    [InlineData(PostQuantumEnvelope.DefaultChunkSize * 2, PostQuantumEnvelope.DefaultChunkSize)]
    public async Task Streams_of_any_length_round_trip_in_chunks(int size, int chunkSize)
    {
        using var key = NewKey();
        var plaintext = RandomNumberGenerator.GetBytes(size);

        var envelope = await SealStreamAsync(key, plaintext, chunkSize);

        // A full last chunk is followed by an empty one, so a full chunk is never mistaken for the end.
        var chunks = size / chunkSize + 1;
        envelope.Should().HaveCount(PostQuantumEnvelope.ChunkedHeaderSize + size + (chunks * PostQuantumEnvelope.TagSize));
        envelope[6].Should().Be(3, "an additional key, chunked");
        (await OpenStreamAsync(key, envelope)).Should().Equal(plaintext);
    }

    [Fact]
    public async Task Any_changed_byte_in_a_stream_is_detected()
    {
        using var key = NewKey();
        var envelope = await SealStreamAsync(key, RandomNumberGenerator.GetBytes(40), chunkSize: 16);

        for (var i = 0; i < envelope.Length; i++)
        {
            var tampered = envelope.ToArray();
            tampered[i] ^= 0x80;
            var open = () => OpenStreamAsync(key, tampered);
            await open.Should().ThrowAsync<CryptographicException>($"byte {i} was changed");
        }
    }

    [Fact]
    public async Task A_stream_cut_short_reordered_or_lengthened_is_detected()
    {
        using var key = NewKey();
        const int chunk = 16 + PostQuantumEnvelope.TagSize;
        var envelope = await SealStreamAsync(key, RandomNumberGenerator.GetBytes(40), chunkSize: 16);
        var header = PostQuantumEnvelope.ChunkedHeaderSize;
        envelope.Should().HaveCount(header + (2 * chunk) + 8 + PostQuantumEnvelope.TagSize);

        var cutAtChunk = envelope[..(header + chunk)];
        var cutAtLastChunk = envelope[..(header + (2 * chunk))];
        var withoutFirstChunk = envelope[..header].Concat(envelope[(header + chunk)..]).ToArray();
        var swapped = envelope[..header].Concat(envelope[(header + chunk)..(header + (2 * chunk))])
            .Concat(envelope[header..(header + chunk)]).Concat(envelope[(header + (2 * chunk))..]).ToArray();
        var lengthened = envelope.Concat(new byte[1]).ToArray();
        var headerOnly = envelope[..header];

        foreach (var bad in new[] { cutAtChunk, cutAtLastChunk, withoutFirstChunk, swapped, lengthened, headerOnly })
        {
            var open = () => OpenStreamAsync(key, bad);
            await open.Should().ThrowAsync<CryptographicException>();
        }
    }

    [Fact]
    public async Task One_shot_and_chunked_envelopes_are_not_confused()
    {
        using var key = NewKey();
        var oneShot = PostQuantumEnvelope.Seal(key, RandomNumberGenerator.GetBytes(100), Context());
        var chunked = await SealStreamAsync(key, RandomNumberGenerator.GetBytes(100), chunkSize: 16);

        var openChunkedInOnePiece = () => PostQuantumEnvelope.Open(key, chunked, Context());
        var openOneShotAsStream = () => OpenStreamAsync(key, oneShot);

        openChunkedInOnePiece.Should().Throw<CryptographicException>().WithMessage("*chunked*");
        await openOneShotAsStream.Should().ThrowAsync<CryptographicException>().WithMessage("*not chunked*");
    }

    [Fact]
    public async Task A_huge_chunk_size_in_a_forged_header_is_refused()
    {
        using var key = NewKey();
        var envelope = await SealStreamAsync(key, Secret, chunkSize: 16);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(envelope.AsSpan(PostQuantumEnvelope.HeaderSize), int.MaxValue);

        var open = () => OpenStreamAsync(key, envelope);
        await open.Should().ThrowAsync<CryptographicException>().WithMessage("*chunk size*");
    }

    private static async Task<byte[]> SealStreamAsync(MLKem key, byte[] plaintext, int chunkSize)
    {
        using var output = new MemoryStream();
        await PostQuantumEnvelope.SealAsync(key, new MemoryStream(plaintext), output, Context(), chunkSize, Ct);
        return output.ToArray();
    }

    private static async Task<byte[]> OpenStreamAsync(MLKem key, byte[] envelope)
    {
        using var output = new MemoryStream();
        await PostQuantumEnvelope.OpenAsync(key, new MemoryStream(envelope), output, Context(), Ct);
        return output.ToArray();
    }
}
