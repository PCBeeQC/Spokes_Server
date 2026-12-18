using System.Text;
using System.Text.Json;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
namespace Spokes_Server.Tests.Core.Models.Core;

public class CompanyProfileTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("data:image/png;base64,iVBORw0KGgoAAAANSUhEUg==", true)]
    [InlineData("some-base64-logo", true)]
    public void CompanyProfile_HasCustomLogo_ReturnsExpected(string? logo, bool expected)
    {
        var profile = new CompanyProfile { LogoBase64 = logo! };
        Assert.Equal(expected, profile.HasCustomLogo);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("data:image/png;base64,iVBORw0KGgoAAAANSUhEUg==", true)]
    [InlineData("some-base64-icon", true)]
    public void CompanyProfile_HasCustomIcon_ReturnsExpected(string? icon, bool expected)
    {
        var profile = new CompanyProfile { IconBase64 = icon! };
        Assert.Equal(expected, profile.HasCustomIcon);
    }

    [Theory]
    [InlineData("{\"Edition\": 0}", "Family")]
    [InlineData("{\"Edition\": 1}", "Business")]
    [InlineData("{\"Edition\": 2}", "Business")]
    public void LegacyEditionConverter_Deserialize_NumericValues_ResolvesCorrectly(string json, string expectedEdition)
    {
        var profile = JsonSerializer.Deserialize<CompanyProfile>(json);
        Assert.NotNull(profile);
        Assert.Equal(expectedEdition, profile.Edition);
    }

    [Theory]
    [InlineData("{\"Edition\": \"Family\"}", "Family")]
    [InlineData("{\"Edition\": \"Business\"}", "Business")]
    [InlineData("{\"Edition\": \"CustomEdition\"}", "CustomEdition")]
    public void LegacyEditionConverter_Deserialize_StringValues_ResolvesCorrectly(string json, string expectedEdition)
    {
        var profile = JsonSerializer.Deserialize<CompanyProfile>(json);
        Assert.NotNull(profile);
        Assert.Equal(expectedEdition, profile.Edition);
    }

    [Theory]
    [InlineData("{\"Edition\": null}", "Business")]
    [InlineData("{}", "Family")]
    public void LegacyEditionConverter_Deserialize_NullOrMissing_ResolvesCorrectly(string json, string expectedEdition)
    {
        var profile = JsonSerializer.Deserialize<CompanyProfile>(json);
        Assert.NotNull(profile);
        Assert.Equal(expectedEdition, profile.Edition);
    }

    [Fact]
    public void LegacyEditionConverter_Read_FallbackForNonNumberNonString_ReturnsBusiness()
    {
        var converter = new LegacyEditionConverter();
        var jsonBytes = Encoding.UTF8.GetBytes("true");
        var reader = new Utf8JsonReader(jsonBytes);
        reader.Read(); // TokenType is True (neither Number nor String)

        var result = converter.Read(ref reader, typeof(string), new JsonSerializerOptions());
        Assert.Equal("Business", result);
    }

    [Fact]
    public void LegacyEditionConverter_Serialize_WritesStringValueAccurately()
    {
        var profileFamily = new CompanyProfile { Edition = "Family" };
        var jsonFamily = JsonSerializer.Serialize(profileFamily);
        Assert.Contains("\"Edition\":\"Family\"", jsonFamily);

        var profileBusiness = new CompanyProfile { Edition = "Business" };
        var jsonBusiness = JsonSerializer.Serialize(profileBusiness);
        Assert.Contains("\"Edition\":\"Business\"", jsonBusiness);
    }

    [Fact]
    public void LegacyEditionConverter_WriteDirectly_WritesExpectedJson()
    {
        var converter = new LegacyEditionConverter();
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            converter.Write(writer, "Family", new JsonSerializerOptions());
        }

        var output = Encoding.UTF8.GetString(stream.ToArray());
        Assert.Equal("\"Family\"", output);
    }

    [Fact]
    public void CompanyProfile_DomainConfigs_AreSynchronizedWithPassThroughProperties()
    {
        var profile = new CompanyProfile();

        // Mutate through domain config
        profile.Branding.CompanyName = "Domain Spokes";
        profile.Contact.AddressCity = "Quebec City";
        profile.Chat.MaxChatCacheSizeMb = 800;
        profile.Push.VapidSubject = "mailto:dev@spokes.sh";
        profile.Backup.BackupsEnabled = true;
        profile.Licensing.LicensePayload = "valid-lic";
        profile.Storage.MaxFileUploadSizeBytes = 50000;
        profile.Auth.AutoCreateEmployeeOnFirstLogin = false;

        // Verify top-level accessors
        Assert.Equal("Domain Spokes", profile.CompanyName);
        Assert.Equal("Quebec City", profile.AddressCity);
        Assert.Equal(800, profile.MaxChatCacheSizeMb);
        Assert.Equal("mailto:dev@spokes.sh", profile.VapidSubject);
        Assert.True(profile.BackupsEnabled);
        Assert.Equal("valid-lic", profile.LicensePayload);
        Assert.Equal(50000, profile.MaxFileUploadSizeBytes);
        Assert.False(profile.AutoCreateEmployeeOnFirstLogin);

        // Mutate through top-level accessors
        profile.CompanyName = "Updated Top";
        profile.AddressCity = "Montreal";
        profile.DateFormat = "dd/MM/yyyy";

        // Verify domain config
        Assert.Equal("Updated Top", profile.Branding.CompanyName);
        Assert.Equal("Montreal", profile.Contact.AddressCity);
        Assert.Equal("dd/MM/yyyy", profile.DateFormat);
    }

    [Fact]
    public void CompanyProfile_DomainConfigs_RoundTripSerializationWorks()
    {
        var original = new CompanyProfile
        {
            CompanyName = "Serialization Test",
            AddressCity = "Ottawa",
            DateFormat = "dd/MM/yyyy"
        };

        var json = JsonSerializer.Serialize(original);
        var deserialized = JsonSerializer.Deserialize<CompanyProfile>(json);

        Assert.NotNull(deserialized);
        Assert.Equal("Serialization Test", deserialized.CompanyName);
        Assert.Equal("Serialization Test", deserialized.Branding.CompanyName);
        Assert.Equal("Ottawa", deserialized.AddressCity);
        Assert.Equal("Ottawa", deserialized.Contact.AddressCity);
        Assert.Equal("dd/MM/yyyy", deserialized.DateFormat);
        Assert.False(deserialized.IsMeetingsEnabled);
    }

    [Fact]
    public void CompanyProfile_MeetingsDefault_IsDisabledOnLegacyUpgradeAndPreservedWhenExplicitlyEnabled()
    {
        var legacyWithoutMeetings = JsonSerializer.Deserialize<CompanyProfile>("""{"Id":"GlobalProfile","Edition":"Family"}""")!;
        Assert.False(legacyWithoutMeetings.IsMeetingsEnabled);
        Assert.False(legacyWithoutMeetings.Meetings.Enabled);

        var legacyEmptyMeetings = JsonSerializer.Deserialize<CompanyProfile>("""{"Id":"GlobalProfile","Meetings":{}}""")!;
        Assert.False(legacyEmptyMeetings.IsMeetingsEnabled);

        var enabledProfile = new CompanyProfile();
        enabledProfile.Meetings.Enabled = true;
        var roundTripped = JsonSerializer.Deserialize<CompanyProfile>(JsonSerializer.Serialize(enabledProfile))!;
        Assert.True(roundTripped.IsMeetingsEnabled);
        Assert.True(roundTripped.Meetings.Enabled);
    }
}

