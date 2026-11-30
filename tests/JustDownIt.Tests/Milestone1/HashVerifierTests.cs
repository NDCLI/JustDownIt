using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using Xunit;

namespace JustDownIt.Tests.Milestone1;

public sealed class HashVerifierTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _samplePath;
    private readonly byte[] _sampleBytes = Encoding.UTF8.GetBytes("JustDownIt-Checksum-Payload-2026");

    public HashVerifierTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_HashTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _samplePath = Path.Combine(_tempDir, "sample.bin");
        File.WriteAllBytes(_samplePath, _sampleBytes);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task VerifyAsync_MatchesMd5Sha1AndSha256()
    {
        var verifier = new HashVerifier();

#pragma warning disable CA5350, CA5351
        var expectedMd5 = Convert.ToHexString(MD5.HashData(_sampleBytes)).ToLowerInvariant();
        var expectedSha1 = Convert.ToHexString(SHA1.HashData(_sampleBytes)).ToLowerInvariant();
#pragma warning restore CA5350, CA5351
        var expectedSha256 = Convert.ToHexString(SHA256.HashData(_sampleBytes)).ToLowerInvariant();

        Assert.True((await verifier.VerifyAsync(_samplePath, HashAlgorithmType.Md5, expectedMd5)).IsMatch);
        Assert.True((await verifier.VerifyAsync(_samplePath, HashAlgorithmType.Sha1, expectedSha1)).IsMatch);
        Assert.True((await verifier.VerifyAsync(_samplePath, HashAlgorithmType.Sha256, expectedSha256)).IsMatch);

        var mismatch = await verifier.VerifyAsync(_samplePath, HashAlgorithmType.Sha256, new string('0', 64));
        Assert.False(mismatch.IsMatch);
    }
}
