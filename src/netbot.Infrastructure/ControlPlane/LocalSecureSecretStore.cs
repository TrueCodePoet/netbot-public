using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace netbot.Infrastructure.ControlPlane;

public interface ILocalSecureSecretStore
{
    Task<string> SetSecretAsync(string? secretRef, string value, CancellationToken cancellationToken = default);

    Task<string?> GetSecretAsync(string secretRef, CancellationToken cancellationToken = default);

    Task DeleteSecretAsync(string secretRef, CancellationToken cancellationToken = default);
}

public sealed class LocalSecureSecretStore : ILocalSecureSecretStore
{
    private const string AesScheme = "aes-gcm-file-key";

    private readonly string secretsPath;
    private readonly string fallbackKeyPath;
    private readonly SemaphoreSlim gate = new(1, 1);

    public LocalSecureSecretStore(string rootPath)
    {
        var storePath = Path.Combine(rootPath, "store");
        Directory.CreateDirectory(storePath);
        secretsPath = Path.Combine(storePath, "channel-secrets.v1.json");
        fallbackKeyPath = Path.Combine(storePath, "channel-secrets.v1.key");
    }

    public async Task<string> SetSecretAsync(string? secretRef, string value, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException("secret value is required.");
        }

        var resolvedSecretRef = string.IsNullOrWhiteSpace(secretRef)
            ? $"secret-{Guid.NewGuid():N}"
            : secretRef.Trim();

        await gate.WaitAsync(cancellationToken);
        try
        {
            var store = await LoadAsync(cancellationToken);
            store[resolvedSecretRef] = Encrypt(value.Trim());
            await SaveAsync(store, cancellationToken);
            return resolvedSecretRef;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<string?> GetSecretAsync(string secretRef, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(secretRef))
        {
            return null;
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            var store = await LoadAsync(cancellationToken);
            return store.TryGetValue(secretRef.Trim(), out var envelope)
                ? Decrypt(envelope)
                : null;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DeleteSecretAsync(string secretRef, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(secretRef))
        {
            return;
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            var store = await LoadAsync(cancellationToken);
            if (store.Remove(secretRef.Trim()))
            {
                await SaveAsync(store, cancellationToken);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Dictionary<string, SecretEnvelope>> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(secretsPath))
        {
            return new Dictionary<string, SecretEnvelope>(StringComparer.Ordinal);
        }

        await using var stream = File.OpenRead(secretsPath);
        var store = await JsonSerializer.DeserializeAsync<Dictionary<string, SecretEnvelope>>(stream, cancellationToken: cancellationToken);
        return store ?? new Dictionary<string, SecretEnvelope>(StringComparer.Ordinal);
    }

    private async Task SaveAsync(Dictionary<string, SecretEnvelope> store, CancellationToken cancellationToken)
    {
        var tempPath = secretsPath + ".tmp";
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, store, cancellationToken: cancellationToken);
        }

        File.Move(tempPath, secretsPath, overwrite: true);
    }

    private SecretEnvelope Encrypt(string value)
    {
        var key = GetOrCreateFallbackKey();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plaintext = Encoding.UTF8.GetBytes(value);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[16];

        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plaintext, cipher, tag);
        return new SecretEnvelope(
            Scheme: AesScheme,
            CipherText: Convert.ToBase64String(cipher),
            Nonce: Convert.ToBase64String(nonce),
            Tag: Convert.ToBase64String(tag));
    }

    private string Decrypt(SecretEnvelope envelope)
    {
        if (!string.Equals(envelope.Scheme, AesScheme, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"unsupported secret envelope scheme '{envelope.Scheme}'. Re-save the endpoint secrets on this host to migrate them to the portable store format.");
        }

        if (string.IsNullOrWhiteSpace(envelope.Nonce) || string.IsNullOrWhiteSpace(envelope.Tag) || string.IsNullOrWhiteSpace(envelope.CipherText))
        {
            throw new InvalidOperationException("invalid AES secret envelope.");
        }

        var key = GetOrCreateFallbackKey();
        var nonce = Convert.FromBase64String(envelope.Nonce);
        var cipher = Convert.FromBase64String(envelope.CipherText);
        var tag = Convert.FromBase64String(envelope.Tag);
        var plaintext = new byte[cipher.Length];

        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, cipher, tag, plaintext);
        return Encoding.UTF8.GetString(plaintext);
    }

    private byte[] GetOrCreateFallbackKey()
    {
        if (File.Exists(fallbackKeyPath))
        {
            return Convert.FromBase64String(File.ReadAllText(fallbackKeyPath).Trim());
        }

        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllText(fallbackKeyPath, Convert.ToBase64String(key));
        return key;
    }

    private sealed record SecretEnvelope(string Scheme, string CipherText, string? Nonce, string? Tag);
}