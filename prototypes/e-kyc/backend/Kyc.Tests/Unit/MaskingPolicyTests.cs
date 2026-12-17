using System.Security.Cryptography;
using Kyc.API.Configuration;
using Kyc.API.DTOs;
using Kyc.API.Services.Ocr;
using Kyc.API.Services.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;

namespace Kyc.Tests.Unit;

public class MaskingPolicyTests
{
    private readonly MaskingPolicyService _m = new();

    [Theory]
    [InlineData("AADHAAR", "XXXXXXXX0124", "XXXX XXXX 0124")]       // already masked by the OCR service
    [InlineData("AADHAAR", "2345 6789 0124", "XXXX XXXX 0124")]     // defensive: a full number never survives
    [InlineData("AADHAAR", "234567890124", "XXXX XXXX 0124")]
    [InlineData("PAN", "ABCPD1234E", "XXXXXX234E")]
    [InlineData("PAN", "abcpd1234e", "XXXXXX234E")]                 // lower case
    [InlineData("PASSPORT", "T9876543", "XXXX6543")]
    [InlineData("DRIVING_LICENSE", "MH12 2019 0012345", "XXXXXXXXXXX2345")] // separators removed
    [InlineData("DRIVING_LICENSE", "MH-12-2019-0012345", "XXXXXXXXXXX2345")]
    [InlineData("VOTER_ID", "XYZ1234567", "XXXXXX4567")]
    [InlineData("PAN", "AB12", "XX12")]                              // short: never more than half visible
    [InlineData("PAN", "A", "X")]
    public void Masks_primary_identifiers(string type, string value, string expected) =>
        Assert.Equal(expected, _m.MaskIdentifier(type, value));

    [Fact]
    public void Aadhaar_never_shows_more_than_four_digits_and_never_invents_any()
    {
        Assert.Equal("XXXX XXXX XXXX", _m.MaskIdentifier("AADHAAR", "12"));
        var masked = _m.MaskIdentifier("AADHAAR", "2345 6789 0124");
        Assert.Equal(4, masked.Count(char.IsDigit));
    }

    [Fact]
    public void Masking_is_idempotent()
    {
        foreach (var (type, value) in new[] { ("PAN", "ABCPD1234E"), ("VOTER_ID", "XYZ1234567"), ("AADHAAR", "XXXXXXXX0124") })
        {
            var once = _m.MaskIdentifier(type, value);
            Assert.Equal(once.Replace(" ", ""), _m.MaskIdentifier(type, once).Replace(" ", ""));
        }
    }

    [Fact]
    public void Only_primary_identifiers_are_masked_and_mrz_lines_are_replaced()
    {
        Assert.Equal("SAMPLE PERSON", _m.Display("PAN", "name", "SAMPLE PERSON"));
        Assert.Equal("XXXXXX234E", _m.Display("PAN", "panNumber", "ABCPD1234E"));
        Assert.Equal(MaskingPolicyRegistry.MrzPlaceholder, _m.Display("PASSPORT", "mrzLine2", "T9876543<7IND..."));
        Assert.Equal("CHECK_DIGITS_VALID", _m.Display("PASSPORT", "mrzStatus", "CHECK_DIGITS_VALID"));
        // Phase 1 mock rows used "documentNumber": masked whatever the document type.
        Assert.Equal("XXXXXX234F", _m.Display(null, "documentNumber", "ABCDE1234F"));
        Assert.Equal("XXXX XXXX 1234", _m.Display("AADHAAR", "documentNumber", "XXXX XXXX 1234"));
    }

    [Fact]
    public void Policy_is_versioned_code_and_aadhaar_is_never_unmaskable()
    {
        Assert.Equal("MASK-2026.12-v1", _m.Version);
        Assert.Contains("AADHAAR", MaskingPolicyRegistry.NeverUnmaskable);
        Assert.Equal(5, MaskingPolicyRegistry.PrimaryIdentifiers.Count);
    }

    [Fact]
    public void Field_dto_has_no_value_for_primary_identifiers()
    {
        var entity = new Kyc.API.Entities.DocumentOcrResult
        {
            Id = Guid.NewGuid(), RecommendedAction = "PROCEED", Engine = "e", EngineVersion = "1", SchemaVersion = "s",
            CatalogueVersion = "c", MaskingPolicyVersion = "m", DocumentType = "PAN",
            Fields =
            {
                new() { FieldName = "panNumber", Label = "PAN", DisplayValue = "XXXXXX234E", IsPrimaryIdentifier = true, IsMasked = true,
                        Sensitivity = "PRIMARY_IDENTIFIER", Band = "HIGH", ValidationStatus = "VALID" },
                new() { FieldName = "name", Label = "Name", DisplayValue = "SAMPLE PERSON", Sensitivity = "PERSONAL", Band = "HIGH",
                        ValidationStatus = "VALID", SortOrder = 1 },
            },
        };
        var dto = DocumentOcrService.ToDto(entity, canUnmask: false);
        var pan = dto.Fields.Single(f => f.Name == "panNumber");
        Assert.Null(pan.Value);
        Assert.Equal("XXXXXX234E", pan.MaskedValue);
        Assert.Equal("SAMPLE PERSON", dto.Fields.Single(f => f.Name == "name").Value);
        Assert.Equal("OCR: text extracted, not verified", dto.VerificationLabel);
        // The DTO type itself cannot carry anything else: its only string-valued properties are listed here.
        var stringProps = typeof(OcrFieldDto).GetProperties().Where(p => p.PropertyType == typeof(string)).Select(p => p.Name).OrderBy(n => n);
        // The Detail* properties hold an outcome, a reason code and fixed wording: never a value.
        Assert.Equal(["Band", "CanonicalKey", "DetailExplanation", "DetailOutcome", "DetailReason", "Label", "MaskedValue", "Name", "Reconciliation", "Sensitivity", "Side", "Source", "Status",
            "ValidationCode", "ValidationStatus", "Value"], stringProps);
    }

    [Fact]
    public void Guidance_never_contains_values_and_covers_full_aadhaar()
    {
        var g = DocumentOcrService.Guidance(["FULL_AADHAAR_VISIBLE", "IMAGE_GLARE", "NAME_NOT_READ"]);
        Assert.Contains(g, x => x.Contains("masked Aadhaar"));
        Assert.Contains(g, x => x.Contains("Glare"));
        Assert.Contains(g, x => x.Contains("could not be read"));
    }
}

public class IdentifierVaultTests
{
    private static IdentifierVault Vault()
    {
        var options = Options.Create(new StorageOptions { EncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) });
        return new IdentifierVault(new EvidenceKeyProvider(options, new Env()));
    }

    [Fact]
    public void Round_trip_and_ciphertext_does_not_contain_the_value()
    {
        var v = Vault();
        var id = Guid.NewGuid();
        var (keyId, nonce, tag, cipher) = v.Protect(id, "panNumber", "ABCPD1234E");
        Assert.NotEqual("ABCPD1234E"u8.ToArray(), cipher);
        Assert.Equal("ABCPD1234E", v.Reveal(id, "panNumber", keyId, nonce, tag, cipher));
    }

    [Fact]
    public void Ciphertext_is_bound_to_its_result_and_field()
    {
        var v = Vault();
        var id = Guid.NewGuid();
        var (keyId, nonce, tag, cipher) = v.Protect(id, "panNumber", "ABCPD1234E");
        Assert.ThrowsAny<CryptographicException>(() => v.Reveal(Guid.NewGuid(), "panNumber", keyId, nonce, tag, cipher));
        Assert.ThrowsAny<CryptographicException>(() => v.Reveal(id, "epicNumber", keyId, nonce, tag, cipher));
        Assert.ThrowsAny<CryptographicException>(() => Vault().Reveal(id, "panNumber", keyId, nonce, tag, cipher)); // other key
    }

    private sealed class Env : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "test";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = "Testing";
    }
}
