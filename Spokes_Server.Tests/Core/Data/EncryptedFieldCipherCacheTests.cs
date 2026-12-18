using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Services.Security;
using Xunit;

namespace Spokes_Server.Tests.Core.Data;

public class EncryptedFieldCipherCacheTests
{
    private static EncryptionService CreateEncryption(string masterPassword)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SPOKES_MASTER_PASSWORD"] = masterPassword
            })
            .Build();
        return new EncryptionService(config);
    }

    [Fact]
    public void EncryptForDisk_WhenLoadedV2CiphertextCannotBeDecryptedWithCurrentMasterPassword_PreservesRawWithoutDoubleEncrypting()
    {
        var originalEnc = CreateEncryption("Original-Master-Password-2026!");
        var wrongEnc = CreateEncryption("Mistyped-Master-Password-2026!");

        var originalCiphertext = originalEnc.Encrypt("s3-secret-access-key");
        Assert.StartsWith(EncryptedFieldCipherCache.EncryptedV2Prefix, originalCiphertext);

        var cacheUnderWrongPassword = new EncryptedFieldCipherCache(wrongEnc);
        bool decrypted = cacheUnderWrongPassword.TryDecryptLoaded("backup:s3:secret", originalCiphertext, out _, out var needsMigration);
        Assert.False(decrypted);
        Assert.False(needsMigration);

        // Saving the untouched raw v2: string must NOT double-encrypt it under the wrong password
        var writtenBack = cacheUnderWrongPassword.EncryptForDisk("backup:s3:secret", originalCiphertext);
        Assert.Equal(originalCiphertext, writtenBack);
        Assert.Equal("s3-secret-access-key", originalEnc.Decrypt(writtenBack));

        // Replacing the field with a genuinely new secret (even one prefixed with "v2:") encrypts normally
        var newSecret = "v2:brand-new-admin-secret";
        var reEncrypted = cacheUnderWrongPassword.EncryptForDisk("backup:s3:secret", newSecret);
        Assert.NotEqual(newSecret, reEncrypted);
        Assert.Equal(newSecret, wrongEnc.Decrypt(reEncrypted));
    }
}
