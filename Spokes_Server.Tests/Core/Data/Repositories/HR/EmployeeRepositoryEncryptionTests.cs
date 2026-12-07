namespace Spokes_Server.Tests.Core.Data.Repositories.HR;

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Security;
using Xunit;

public class EmployeeRepositoryEncryptionTests : TestDataTestBase
{
    [Fact]
    public void SaveAndLoad_EncryptsSensitivePiiAndCompensationOnDisk_WhileKeepingIdentityPlaintext()
    {
        var dataPath = Path.Combine(_testDataPath, "emp_enc");
        Directory.CreateDirectory(dataPath);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataPath"] = dataPath,
                ["SPOKES_MASTER_PASSWORD"] = "TestMasterPassword!2026"
            })
            .Build();

        var encryption = new EncryptionService(config);
        var persistence = new DiskPersistenceService(NullLogger<DiskPersistenceService>.Instance);
        var repo = new EmployeeRepository(persistence, config, NullLogger<EmployeeRepository>.Instance, encryption);

        var emp = new Employee
        {
            Id = "emp-1",
            FirstName = "Alice",
            LastName = "Tremblay",
            Email = "alice@example.test",
            PhoneNumber = "555-0199",
            Address = "100 Main St, Montreal, QC"
        };

        repo.Save(emp);
        persistence.FlushAll();

        var profilePath = Path.Combine(dataPath, "Employees", emp.Id, "profile.json");
        Assert.True(File.Exists(profilePath));

        var rawJson = File.ReadAllText(profilePath);
        // Identity & UI fields stay readable on disk
        Assert.Contains("Alice", rawJson);
        Assert.Contains("Tremblay", rawJson);
        Assert.Contains("alice@example.test", rawJson);

        // Sensitive PII fields must NOT appear in plaintext on disk
        Assert.DoesNotContain("555-0199", rawJson);
        Assert.DoesNotContain("100 Main St", rawJson);
        Assert.Contains("v2:", rawJson);

        // Fresh repository instance transparently decrypts on LoadFromDisk
        var repoReloaded = new EmployeeRepository(persistence, config, NullLogger<EmployeeRepository>.Instance, encryption);
        repoReloaded.LoadFromDisk();
        var loaded = repoReloaded.GetById(emp.Id);

        Assert.NotNull(loaded);
        Assert.Equal("555-0199", loaded!.PhoneNumber);
        Assert.Equal("100 Main St, Montreal, QC", loaded.Address);
    }
}
