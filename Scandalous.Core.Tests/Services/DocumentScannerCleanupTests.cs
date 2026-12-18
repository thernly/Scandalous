using System.Diagnostics.CodeAnalysis;
using NAPS2.Images;
using NAPS2.Images.ImageSharp;
using NAPS2.ImportExport;
using NAPS2.Scan;
using Scandalous.Core.Enums;
using Scandalous.Core.Models;
using Scandalous.Core.Services;

namespace Scandalous.Core.Tests.Services;

public class DocumentScannerCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScanDocuments_BatchFails_DeletesPreviewsAndDisposesAllPages(bool failInSecondBatch)
    {
        using var context = CreateContext();
        var first = await CreatePageAsync(context);
        var second = failInSecondBatch ? await CreatePageAsync(context) : null;
        var failure = new IOException("Scanner disconnected");
        using var scanner = new TestScanner(batch => batch == 1 && failInSecondBatch
            ? Pages(first)
            : PagesThenFail(second ?? first, failure));
        var previews = ObservePreviews(scanner);

        var thrown = await Assert.ThrowsAsync<IOException>(() => scanner.ScanDocuments(
            Configuration(), TestContext.Current.CancellationToken, () => Task.FromResult(true)));

        Assert.Same(failure, thrown);
        Assert.Equal(failInSecondBatch ? 2 : 1, previews.Count);
        AssertCleaned(previews, second == null ? [first] : [first, second]);
    }

    [Fact]
    public async Task ScanDocuments_CanceledAfterPage_DeletesPreviewAndDisposesPage()
    {
        using var context = CreateContext();
        var page = await CreatePageAsync(context);
        using var cts = new CancellationTokenSource();
        using var scanner = new TestScanner(_ => CancelAfterPage(page, cts));
        var previews = ObservePreviews(scanner);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scanner.ScanDocuments(Configuration(), cts.Token));

        Assert.Single(previews);
        AssertCleaned(previews, [page]);
    }

    [Fact]
    public async Task ScanDocuments_CanceledAsPageArrives_DisposesUnconsumedPage()
    {
        using var context = CreateContext();
        var page = await CreatePageAsync(context);
        using var cts = new CancellationTokenSource();
        using var scanner = new TestScanner(_ => CancelBeforePage(page, cts));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scanner.ScanDocuments(Configuration(), cts.Token));

        Assert.Throws<ObjectDisposedException>(() => page.Clone());
    }

    [Fact]
    public async Task ScanDocuments_PreviewSubscriberThrows_PreservesErrorAndCleansPage()
    {
        using var context = CreateContext();
        var page = await CreatePageAsync(context);
        using var scanner = new TestScanner(_ => Pages(page));
        var previews = ObservePreviews(scanner);
        var failure = new InvalidOperationException("Preview failed");
        scanner.PageScanned += (_, _) => throw failure;

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => scanner.ScanDocuments(
            Configuration(), TestContext.Current.CancellationToken));

        Assert.Same(failure, thrown);
        Assert.Single(previews);
        AssertCleaned(previews, [page]);
    }

    [Fact]
    public async Task ScanDocuments_PreviewWriteFails_DeletesPartialFileAndDisposesPage()
    {
        using var context = CreateContext();
        var page = await CreatePageAsync(context);
        var previews = new List<string>();
        var failure = new IOException("Disk full");
        using var scanner = new TestScanner(_ => Pages(page))
        {
            SavePreview = (_, path) =>
            {
                previews.Add(path);
                File.WriteAllText(path, "partial preview");
                throw failure;
            }
        };

        var thrown = await Assert.ThrowsAsync<IOException>(() => scanner.ScanDocuments(
            Configuration(), TestContext.Current.CancellationToken));

        Assert.Same(failure, thrown);
        Assert.Single(previews);
        AssertCleaned(previews, [page]);
    }

    [Fact]
    public async Task ScanDocuments_PreviewCannotBeDeleted_StillCleansOtherPagesAndPreservesScanError()
    {
        using var context = CreateContext();
        var first = await CreatePageAsync(context);
        var second = await CreatePageAsync(context);
        var failure = new IOException("Scanner disconnected");
        using var scanner = new TestScanner(_ => PagesThenFail(first, failure, second));
        var previews = ObservePreviews(scanner);
        scanner.PageScanned += (_, e) =>
        {
            if (previews.Count == 1)
            {
                // File.Delete must refuse a directory, simulating an inaccessible preview target.
                File.Delete(e.ImageFilePath);
                Directory.CreateDirectory(e.ImageFilePath);
            }
        };

        try
        {
            var thrown = await Assert.ThrowsAsync<IOException>(() => scanner.ScanDocuments(
                Configuration(), TestContext.Current.CancellationToken));

            Assert.Same(failure, thrown);
            Assert.Equal(2, previews.Count);
            Assert.True(Directory.Exists(previews[0]));
            Assert.False(File.Exists(previews[1]));
            Assert.Throws<ObjectDisposedException>(() => first.Clone());
            Assert.Throws<ObjectDisposedException>(() => second.Clone());
        }
        finally
        {
            if (previews.Count > 0)
            {
                Directory.Delete(previews[0]);
                var parent = Path.GetDirectoryName(previews[0])!;
                if (Path.GetFileName(parent).StartsWith("scandalous-scan-", StringComparison.Ordinal))
                    Directory.Delete(parent);
            }
        }
    }

    [Fact]
    public async Task ScanDocuments_Succeeds_ExportsBeforeCleaningPrivatePreviewDirectory()
    {
        using var context = CreateContext();
        var page = await CreatePageAsync(context);
        using var scanner = new TestScanner(_ => Pages(page));
        var previews = ObservePreviews(scanner);
        var output = Directory.CreateTempSubdirectory("scandalous-cleanup-test-");
        try
        {
            scanner.PageScanned += (_, e) =>
            {
                Assert.True(File.Exists(e.ImageFilePath));
                if (!OperatingSystem.IsWindows())
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                        File.GetUnixFileMode(Path.GetDirectoryName(e.ImageFilePath)!));
            };
            var configuration = Configuration();
            configuration.OutputFolder = output.FullName;
            var result = await scanner.ScanDocuments(configuration, TestContext.Current.CancellationToken);

            Assert.Equal(1, result.CapturedPageCount);
            Assert.True(File.Exists(Assert.Single(result.OutputFiles)));
            Assert.Single(previews);
            AssertCleaned(previews, [page]);
        }
        finally
        {
            output.Delete(recursive: true);
        }
    }

    private static ScanConfiguration Configuration() => new()
    {
        OutputFolder = Path.GetTempPath(),
        OutputBaseFileName = "cleanup-test",
        SelectedScannerName = "Test scanner",
        ScannerPaperSource = ScannerPaperSource.Flatbed,
        DocumentOptions = DocumentOptions.Combined,
        OcrEnabled = false
    };

    private static List<string> ObservePreviews(DocumentScanner scanner)
    {
        var paths = new List<string>();
        scanner.PageScanned += (_, e) => paths.Add(e.ImageFilePath);
        return paths;
    }

    private static void AssertCleaned(List<string> previews, ProcessedImage[] pages)
    {
        foreach (var path in previews)
        {
            Assert.False(File.Exists(path));
            Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
        }
        foreach (var page in pages)
            Assert.Throws<ObjectDisposedException>(() => page.Clone());
    }

    [SuppressMessage("Usage", "CA2252", Justification = "Uses the same NAPS2 image context as the scanner under test.")]
    private static ScanningContext CreateContext() => new(new ImageSharpImageContext());

    [SuppressMessage("Usage", "CA2252", Justification = "Creates a real, small PNG page for scanner cleanup tests.")]
    private static async Task<ProcessedImage> CreatePageAsync(ScanningContext context)
    {
        using var image = context.ImageContext.Create(2, 2, ImagePixelFormat.RGB24);
        using var stream = new MemoryStream();
        image.Save(stream, ImageFileFormat.Png);
        stream.Position = 0;
        await using var pages = new ImageImporter(context).Import(stream).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await pages.MoveNextAsync());
        return pages.Current;
    }

    private static async IAsyncEnumerable<ProcessedImage> Pages(ProcessedImage page)
    {
        await Task.Yield();
        yield return page;
    }

    private static async IAsyncEnumerable<ProcessedImage> PagesThenFail(ProcessedImage page, Exception failure,
        ProcessedImage? secondPage = null)
    {
        await Task.Yield();
        yield return page;
        if (secondPage != null)
            yield return secondPage;
        throw failure;
    }

    private static async IAsyncEnumerable<ProcessedImage> CancelAfterPage(ProcessedImage page, CancellationTokenSource cts)
    {
        await Task.Yield();
        yield return page;
        cts.Cancel();
        cts.Token.ThrowIfCancellationRequested();
    }

    private static async IAsyncEnumerable<ProcessedImage> CancelBeforePage(ProcessedImage page, CancellationTokenSource cts)
    {
        await Task.Yield();
        cts.Cancel();
        yield return page;
    }

    private sealed class TestScanner(Func<int, IAsyncEnumerable<ProcessedImage>> batches) : DocumentScanner
    {
        private int _batch;
        public Action<ProcessedImage, string>? SavePreview { get; init; }

        internal override Task<List<ScanDevice>> DiscoverDevicesAsync(TimeSpan timeout, CancellationToken ct = default) =>
            Task.FromResult(new List<ScanDevice> { new(Driver.Escl, "http://scanner.invalid/eSCL", "Test scanner") });

        internal override IAsyncEnumerable<ProcessedImage> ScanImagesAsync(ScanOptions options, CancellationToken cancellationToken) =>
            batches(++_batch);

        internal override void SaveImageAsPng(ProcessedImage image, string outputFile)
        {
            if (SavePreview != null)
                SavePreview(image, outputFile);
            else
                base.SaveImageAsPng(image, outputFile);
        }
    }
}
