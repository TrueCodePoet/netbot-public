using netbot.Infrastructure.ControlPlane;

namespace netbot.Infrastructure.Tests;

public sealed class LocalSecureSecretStoreTests
{
    [Fact]
    public async Task SecretStore_RoundTripsAndDeletesSecrets()
    {
        var root = Path.Combine(Path.GetTempPath(), "netbot-secret-store-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var store = new LocalSecureSecretStore(root);
            var secretRef = await store.SetSecretAsync(null, "super-secret-token");
            var resolved = await store.GetSecretAsync(secretRef);

            Assert.False(string.IsNullOrWhiteSpace(secretRef));
            Assert.Equal("super-secret-token", resolved);

            await store.DeleteSecretAsync(secretRef);
            var deleted = await store.GetSecretAsync(secretRef);
            Assert.Null(deleted);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}