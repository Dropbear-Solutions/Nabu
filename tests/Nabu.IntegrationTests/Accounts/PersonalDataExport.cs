using System.IO.Compression;
using System.Text.Json;
using Nabu.Infrastructure.Identity;

namespace Nabu.IntegrationTests.Accounts;

/// <summary>ADM-09 (ADR 0075): reads the JSON document out of a personal-data zip.</summary>
public static class PersonalDataExport
{
    public static JsonDocument Json(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip));
        using var stream = archive.GetEntry(PersonalDataService.DataFileName)!.Open();
        return JsonDocument.Parse(stream);
    }
}
