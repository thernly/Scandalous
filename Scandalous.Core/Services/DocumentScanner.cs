using NAPS2.Images;
using NAPS2.Images.ImageSharp;
using NAPS2.Ocr;
using NAPS2.Pdf;
using NAPS2.Scan;
using Scandalous.Core.Enums;
using Scandalous.Core.Models;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Scandalous.Core.Services
{
    public class DocumentScanner : IDocumentScanner
    {
        private readonly ScanController _scanController;
        private readonly ScanningContext _scanningContext;
        public event EventHandler<PageScannedEventArgs>? PageScanned;
        private bool _disposed = false;

        public DocumentScanner() : this(CreateImageContext())
        {
        }

        [SuppressMessage("Usage", "CA2252:This API requires opting into preview features", Justification = "DocumentScanner intentionally encapsulates NAPS2's preview image context.")]
        private DocumentScanner(ImageContext imageContext)
        {
            _scanningContext = new ScanningContext(imageContext);
            _scanController = new ScanController(_scanningContext);
        }

        public async Task<ScanResult> ScanDocuments(ScanConfiguration configuration, CancellationToken cancellationToken = default, Func<Task<bool>>? promptForMorePages = null)
        {
            ThrowIfDisposed();

            ArgumentNullException.ThrowIfNull(configuration);

            if (string.IsNullOrWhiteSpace(configuration.OutputFolder))
            {
                throw new ArgumentException("Output folder cannot be null, empty, or whitespace.", nameof(configuration));
            }

            if (string.IsNullOrWhiteSpace(configuration.OutputBaseFileName))
            {
                throw new ArgumentException("Output base file name cannot be null, empty, or whitespace.", nameof(configuration));
            }

            // Re-discover the scanner at scan time to get a fresh ScanDevice handle.
            var deviceList = await DiscoverDevicesAsync(TimeSpan.FromSeconds(10), cancellationToken);
            var device = deviceList.FirstOrDefault(d => d.Name == configuration.SelectedScannerName);

            if (device == null)
            {
                // Fall back to a longer discovery timeout.
                deviceList = await DiscoverDevicesAsync(TimeSpan.FromSeconds(20), cancellationToken);
                device = deviceList.FirstOrDefault(d => d.Name == configuration.SelectedScannerName);
            }

            if (device == null)
                throw new InvalidOperationException("The selected scanner is offline.");
            var options = PrepareScanOptions(device, configuration);
            List<ProcessedImage> processedImages = [];
            var imageFiles = new List<string>();
            var outputFiles = new List<string>();
            var tempFolder = Directory.CreateTempSubdirectory("scandalous-scan-");
            try
            {
                await PerformScanning(options, processedImages, imageFiles, tempFolder.FullName, cancellationToken);

                bool isFlatbedCombined = configuration.ScannerPaperSource == ScannerPaperSource.Flatbed
                    && configuration.DocumentOptions == DocumentOptions.Combined
                    && promptForMorePages != null;

                while (isFlatbedCombined && await promptForMorePages!())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await PerformScanning(options, processedImages, imageFiles, tempFolder.FullName, cancellationToken);
                }

                if (processedImages.Count > 0)
                {
                    outputFiles = await ExportImagesToPdfAsync(configuration, processedImages, cancellationToken);
                }

                return new ScanResult
                {
                    CapturedPageCount = processedImages.Count,
                    OutputFiles = outputFiles
                };
            }
            finally
            {
                CleanUpImageFiles(imageFiles);
                DisposeImages(processedImages);
                try
                {
                    // Only remove our own directory, and only when empty.
                    tempFolder.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Debug.WriteLine($"Error deleting scan temporary directory: {ex.Message}");
                }
            }
        }

        private static ScanOptions PrepareScanOptions(ScanDevice device, ScanConfiguration configuration)
        {
            var options = GetScanOptions(device, configuration.ColorMode, configuration.ScannerPaperSource, configuration.PaperSize);
            options.AutoDeskew = configuration.AutoDeskew;
            options.ExcludeBlankPages = configuration.ExcludeBlankPages;
            options.Dpi = configuration.ScanResolutionDPI;
            return options;
        }

        private async Task PerformScanning(ScanOptions scanOptions, List<ProcessedImage> images,
            List<string> tempFiles, string tempFolder, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await foreach (var image in ScanImagesAsync(scanOptions, cancellationToken).WithCancellation(cancellationToken))
            {
                // The scan session owns each page immediately, even if cancellation or saving fails.
                images.Add(image);
                cancellationToken.ThrowIfCancellationRequested();
                Guid guid = Guid.CreateVersion7();
                var outputFile = Path.Combine(tempFolder, $"scan-{guid}.png");
                tempFiles.Add(outputFile);
                SaveImageAsPng(image, outputFile);
                OnPageScanned(outputFile);
            }
        }

        [SuppressMessage("Usage", "CA2252:This API requires opting into preview features", Justification = "DocumentScanner intentionally encapsulates NAPS2's preview image APIs.")]
        private static ImageContext CreateImageContext() => new ImageSharpImageContext();

        [SuppressMessage("Usage", "CA2252:This API requires opting into preview features", Justification = "DocumentScanner intentionally encapsulates NAPS2's preview image APIs.")]
        internal virtual void SaveImageAsPng(ProcessedImage image, string outputFile) => image.Save(outputFile, ImageFileFormat.Png);

        internal virtual IAsyncEnumerable<ProcessedImage> ScanImagesAsync(ScanOptions options, CancellationToken cancellationToken) =>
            _scanController.Scan(options, cancellationToken);

        private async Task<List<string>> ExportImagesToPdfAsync(ScanConfiguration configuration, IList<ProcessedImage> processedImages, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (configuration.OcrEnabled)
            {
                _scanningContext.OcrEngine = TesseractOcrEngine.Bundled(configuration.TessdataFolder);
            }
            var pdfExporter = new PdfExporter(_scanningContext);
            if (configuration.DocumentOptions == DocumentOptions.Combined)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var outputFile = GetAvailableFilePath(configuration.OutputFolder, configuration.OutputBaseFileName);
                await ExportPdfAsync(pdfExporter, outputFile, processedImages, configuration.OcrEnabled, configuration.TessdataLanguageCode);
                return [outputFile];
            }
            else
            {
                var outputFiles = new List<string>(processedImages.Count);
                foreach (var image in processedImages)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var outputFile = GetAvailableFilePath(configuration.OutputFolder, configuration.OutputBaseFileName);
                    await ExportPdfAsync(pdfExporter, outputFile, [image], configuration.OcrEnabled, configuration.TessdataLanguageCode);
                    outputFiles.Add(outputFile);
                }
                return outputFiles;
            }
        }

        private static string GetAvailableFilePath(string folder, string baseName)
        {
            var candidate = Path.Combine(folder, $"{baseName}.pdf");
            if (!File.Exists(candidate))
                return candidate;

            int counter = 2;
            while (true)
            {
                candidate = Path.Combine(folder, $"{baseName}_{counter}.pdf");
                if (!File.Exists(candidate))
                    return candidate;
                counter++;
            }
        }

        private static async Task ExportPdfAsync(PdfExporter pdfExporter, string outputFile, IList<ProcessedImage> images, bool ocrEnabled, string languageCode)
        {
            if (ocrEnabled)
            {
                var selectedLanguage = string.IsNullOrWhiteSpace(languageCode) ? "eng" : languageCode;
                await pdfExporter.Export(outputFile, images, ocrParams: new OcrParams(selectedLanguage));
            }
            else
            {
                await pdfExporter.Export(outputFile, images);
            }
        }

        private static void CleanUpImageFiles(IList<string> imageFiles)
        {
            foreach (var file in imageFiles)
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Debug.WriteLine($"Error deleting temporary file {file}: {ex.Message}");
                }
            }

        }
        private static void DisposeImages(List<ProcessedImage> images)
        {
            foreach (var image in images)
            {
                try
                {
                    image.Dispose();
                }
                catch (Exception ex)
                {
                    // A cleanup failure must not hide the scan error or strand the remaining pages.
                    System.Diagnostics.Debug.WriteLine($"Error disposing scanned image: {ex.Message}");
                }
            }
            images.Clear();
        }


        private static ScanOptions GetScanOptions(ScanDevice device, ScannerColorMode colorMode, ScannerPaperSource scannerPaperSource, ScannerPaperSize scannerPaperSize)
        {
            var options = new ScanOptions
            {
                Device = device,
                PaperSource = scannerPaperSource switch
                {
                    ScannerPaperSource.Flatbed => PaperSource.Flatbed,
                    ScannerPaperSource.FeederSimplex => PaperSource.Feeder,
                    ScannerPaperSource.FeederDuplex => PaperSource.Duplex,
                    _ => PaperSource.Auto // Default to Auto if unspecified or for ScannerPaperSource.Auto
                },
                PageSize = GetPageSize(scannerPaperSize),
                Dpi = 300, // Default DPI, overridden by configuration.ScanResolutionDPI
                BitDepth = GetBitDepth(colorMode),
            };

            return options;
        }

        private static PageSize GetPageSize(ScannerPaperSize size) => size switch
        {
            ScannerPaperSize.A4 => PageSize.A4,
            ScannerPaperSize.Legal => PageSize.Legal,
            _ => PageSize.Letter
        };

        private static BitDepth GetBitDepth(ScannerColorMode mode) => mode switch
        {
            ScannerColorMode.Grayscale => BitDepth.Grayscale,
            ScannerColorMode.BlackAndWhite => BitDepth.BlackAndWhite,
            ScannerColorMode.Color => BitDepth.Color,
            _ => BitDepth.Grayscale // Default case
        };

        private async Task<ScanDevice?> GetFirstAvailableDevice() // Return nullable if no device is an acceptable state before throwing
        {
            var deviceList = await _scanController.GetDeviceList();
            return deviceList.FirstOrDefault(); // Simplified
        }

        public async Task<List<ScanDevice>> GetScanDevicesAsync()
        {
            ThrowIfDisposed();
            return await DiscoverDevicesAsync(TimeSpan.FromSeconds(3));
        }

        internal virtual async Task<List<ScanDevice>> DiscoverDevicesAsync(
            TimeSpan timeout, CancellationToken ct = default)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                return await MacEsclDiscoveryService.DiscoverAsync(timeout, ct);

            var driver = GetPlatformDriver();
            var devices = new List<ScanDevice>();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                await foreach (var device in _scanController.GetDevices(driver, cts.Token))
                    devices.Add(device);
            }
            catch (OperationCanceledException)
            {
                // Timeout expired — return whatever was found
            }
            return devices;
        }

        private static Driver GetPlatformDriver()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return Driver.Default;  // WIA
            return Driver.Sane;         // SANE airscan backend on Linux
        }

        protected virtual void OnPageScanned(string imageFilePath)
        {
            PageScanned?.Invoke(this, new PageScannedEventArgs(imageFilePath));
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(DocumentScanner));
        }

        // IDisposable Implementation
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposed) return;

            if (disposing && _scanningContext is IDisposable disposableContext)
            {
                disposableContext.Dispose();
            }
            // Free unmanaged resources (unmanaged objects) and override a finalizer below.
            // Set large fields to null.
            _disposed = true;
        }

        // Override finalizer only if Dispose(bool disposing) has code to free unmanaged resources.
        ~DocumentScanner()
        {
            Dispose(false);
        }
    }
}
