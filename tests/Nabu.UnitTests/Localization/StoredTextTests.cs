using Microsoft.Extensions.Localization;
using Nabu.Infrastructure.Exports;
using Nabu.Infrastructure.Recordings;
using Nabu.Web.Localization;

namespace Nabu.UnitTests.Localization;

/// <summary>L10N-01: every message a job stores is a key of the shared resource, so it is translated when shown.</summary>
public sealed class StoredTextTests
{
    [Fact]
    public void Every_stored_message_is_listed()
    {
        var keys = StoredText.Keys(new KeyLocalizer());

        keys.Should().Contain(
        [
            ExportGuideJobHandler.GenericFailure,
            ExportGuideJobHandler.NoAccess,
            ExportGuideJobHandler.NotPublished,
            ExportGuideJobHandler.NoPageAccess,
            ExportGuideJobHandler.PageNotPublished,
            PdfGuideExporter.Unavailable,
            GenerateGuideJobHandler.GenericFailure,
            GenerateGuideJobHandler.NoLongerAllowed,
            GenerateGuideJobHandler.NoSteps,
            Nabu.Infrastructure.Library.BulkActionService.GenericFailure,
        ]);
    }

    private sealed class KeyLocalizer : IStringLocalizer
    {
        public LocalizedString this[string name] => new(name, name);

        public LocalizedString this[string name, params object[] arguments] => new(name, name);

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
