using OccipLab.Connector.Security;
using OccipLab.Connector.Storage;

namespace OccipLab.Connector.Core.Tests;

public sealed class SecretStoreAndSanitizerTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "fc-secret-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private FileSecretStore Store(ISecretProtector protector) => new(Path.Combine(_folder, "config", "credential.bin"), protector);

    // Reverses the bytes: enough to prove the file holds what the protector made, not the plain text.
    private sealed class ReversingProtector : ISecretProtector
    {
        public byte[] Protect(byte[] plain) => plain.Reverse().ToArray();

        public byte[] Unprotect(byte[] protectedBytes) => protectedBytes.Reverse().ToArray();
    }

    [Fact]
    public async Task A_saved_credential_is_read_back_and_the_file_holds_only_what_the_protector_made()
    {
        var store = Store(new ReversingProtector());
        await store.SaveCredentialAsync(new Secret("cvfc_PL1.AG1.s3cret"), CancellationToken.None);
        var onDisk = await File.ReadAllBytesAsync(Path.Combine(_folder, "config", "credential.bin"));
        Assert.DoesNotContain("s3cret", System.Text.Encoding.UTF8.GetString(onDisk), StringComparison.Ordinal);
        var loaded = await store.LoadCredentialAsync(CancellationToken.None);
        Assert.Equal("cvfc_PL1.AG1.s3cret", loaded!.Value.Reveal());
        Assert.False(File.Exists(Path.Combine(_folder, "config", "credential.bin.tmp")));
    }

    [Fact]
    public async Task No_file_means_not_paired_and_delete_removes_the_credential()
    {
        var store = Store(new ReversingProtector());
        Assert.Null(await store.LoadCredentialAsync(CancellationToken.None));
        await store.SaveCredentialAsync(new Secret("x"), CancellationToken.None);
        await store.DeleteCredentialAsync(CancellationToken.None);
        Assert.Null(await store.LoadCredentialAsync(CancellationToken.None));
        await store.DeleteCredentialAsync(CancellationToken.None); // deleting again is fine
    }

    [Fact]
    public async Task An_empty_credential_is_refused_and_an_unreadable_file_reads_as_not_paired()
    {
        var store = Store(new ReversingProtector());
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveCredentialAsync(default, CancellationToken.None));
        Directory.CreateDirectory(Path.Combine(_folder, "config"));
        await File.WriteAllBytesAsync(Path.Combine(_folder, "config", "credential.bin"), [1, 2, 3]);
        // DPAPI cannot open a blob from another machine or another account: that is the same as not being paired.
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(await new FileSecretStore(Path.Combine(_folder, "config", "credential.bin"), new DpapiSecretProtector())
                .LoadCredentialAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task On_windows_the_credential_is_encrypted_with_dpapi_and_round_trips()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // DPAPI exists only on Windows; the Linux path is covered by the permission test below
        }

        var store = Store(new DpapiSecretProtector());
        await store.SaveCredentialAsync(new Secret("cvfc_PL1.AG1.dpapi-secret"), CancellationToken.None);
        var onDisk = System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Path.Combine(_folder, "config", "credential.bin")));
        Assert.DoesNotContain("dpapi-secret", onDisk, StringComparison.Ordinal);
        Assert.Equal("cvfc_PL1.AG1.dpapi-secret", (await store.LoadCredentialAsync(CancellationToken.None))!.Value.Reveal());
    }

    [Fact]
    public async Task On_linux_the_credential_file_is_readable_only_by_its_owner()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var store = Store(new ClearSecretProtector());
        await store.SaveCredentialAsync(new Secret("cvfc_PL1.AG1.s"), CancellationToken.None);
        var mode = File.GetUnixFileMode(Path.Combine(_folder, "config", "credential.bin"));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
    }

    [Theory]
    [InlineData("token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJjb25uZWN0b3IifQ.c2lnbmF0dXJlLXZhbHVl failed")]
    [InlineData("credential cvfc_PL01J.AG01J.abcdefghijklmnopqrstuvwxyz0123456789ABCDEFG used")]
    [InlineData("Authorization: Bearer abcdef1234567890abcdef")]
    [InlineData("Authorization: Connector cvfc_PL1.AG1.abcdefgh1234")]
    [InlineData("GET https://acct.blob.core.windows.net/c/b?sv=2024&sig=AbCdEf%2Bxyz&se=2026 failed")]
    public void Anything_that_looks_like_a_token_a_credential_or_a_signature_is_hidden(string text)
    {
        var redacted = LogSanitizer.Redact(text);
        Assert.Contains(LogSanitizer.Replacement, redacted, StringComparison.Ordinal);
        foreach (var leaked in new[] { "eyJhbGci", "c2lnbmF0dXJl", "abcdefghijklmnop", "abcdef1234567890", "AbCdEf", "abcdefgh1234" })
        {
            Assert.DoesNotContain(leaked, redacted, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Ordinary_text_is_left_alone_and_a_tail_is_bounded_on_a_character_boundary()
    {
        Assert.Equal("epoch 3 of 50: loss 0.41", LogSanitizer.Redact("epoch 3 of 50: loss 0.41"));
        var tail = LogSanitizer.Tail(new string('é', 5000), 100);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(tail) <= 100);
        Assert.All(tail, c => Assert.Equal('é', c));
        // A token that sits at the cut is redacted before the cut, so half of it can never show.
        var cut = LogSanitizer.Tail(new string('x', 4090) + " eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJjb25uZWN0b3IifQ.c2lnbmF0dXJl", 60);
        Assert.DoesNotContain("eyJ", cut, StringComparison.Ordinal);
    }
}
