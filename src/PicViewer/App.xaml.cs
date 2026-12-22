using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PicViewer.Core;
using PicViewer.Core.Metadata;
using PicViewer.Core.Models;
using PicViewer.ViewModels;

namespace PicViewer;

public partial class App : Application
{
    private AppPaths? _paths;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        string? dataDirectory = null;
        string? selfTestReportPath = null;
        string? captureDirectory = null;
        string? exportTagJobPath = null;
        string? applyTagResultPath = null;
        string? tagReportPath = null;
        var startupFolders = new List<string>();
        for (var i = 0; i < e.Args.Length; i++)
        {
            var arg = e.Args[i];
            if (arg == "--data-dir" && i + 1 < e.Args.Length)
            {
                dataDirectory = e.Args[++i];
            }
            else if (arg.StartsWith("--data-dir=", StringComparison.OrdinalIgnoreCase))
            {
                dataDirectory = arg["--data-dir=".Length..];
            }
            else if ((arg is "--add-folder" or "--add-file" or "--open" or "--folder") && i + 1 < e.Args.Length)
            {
                startupFolders.Add(e.Args[++i]);
            }
            else if (arg == "--self-test" && i + 1 < e.Args.Length)
            {
                selfTestReportPath = e.Args[++i];
            }
            else if (arg == "--capture-ui" && i + 1 < e.Args.Length)
            {
                captureDirectory = e.Args[++i];
            }
            else if (arg == "--export-tag-job" && i + 1 < e.Args.Length)
            {
                exportTagJobPath = e.Args[++i];
            }
            else if (arg == "--apply-tags" && i + 1 < e.Args.Length)
            {
                applyTagResultPath = e.Args[++i];
            }
            else if (arg == "--tag-report" && i + 1 < e.Args.Length)
            {
                tagReportPath = e.Args[++i];
            }
            else if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                startupFolders.Add(arg);
            }
        }

        if (exportTagJobPath is not null || applyTagResultPath is not null)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunTagToolAsync(dataDirectory, exportTagJobPath, applyTagResultPath, tagReportPath);
            return;
        }

        try
        {
            _paths = new AppPaths(dataDirectory);
            var settings = new SettingsStore(_paths).Load();
            var viewModel = new AppViewModel(_paths, settings);
            var window = new MainWindow(viewModel, startupFolders, settings);
            MainWindow = window;
            window.Show();
            if (!string.IsNullOrWhiteSpace(selfTestReportPath))
            {
                _ = RunSelfTestAsync(window, viewModel, selfTestReportPath);
            }
            else if (!string.IsNullOrWhiteSpace(captureDirectory))
            {
                _ = RunCaptureAsync(window, viewModel, captureDirectory);
            }
        }
        catch (Exception ex)
        {
            try
            {
                var logRoot = _paths?.ConfigRoot ?? Path.Combine(AppContext.BaseDirectory, "Data");
                Directory.CreateDirectory(logRoot);
                File.AppendAllText(
                    Path.Combine(logRoot, "startup-error.log"),
                    $"[{DateTime.Now:O}] {ex}\n\n");
            }
            catch (Exception)
            {
            }

            MessageBox.Show(
                $"无法启动喵喵图库：\n{ex.Message}",
                "喵喵图库",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMilliseconds)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.ElapsedMilliseconds < timeoutMilliseconds)
        {
            await Task.Delay(120);
        }
    }

    /// <summary>
    /// Headless AI-tagging bridge:
    ///   --export-tag-job job.json           export tag library + images to a JSON job
    ///   --apply-tags result.json            validate + write AI tags (manual Override wins)
    ///   --tag-report report.json            optional machine-readable summary for either command
    /// Combine with --data-dir to target an isolated store. Exit code 0 = success, 1 = error.
    /// </summary>
    private async Task RunTagToolAsync(
        string? dataDirectory,
        string? exportPath,
        string? applyPath,
        string? reportPath)
    {
        var exitCode = 0;
        object report;
        LibraryService? library = null;
        try
        {
            if (exportPath is not null && applyPath is not null)
            {
                throw new InvalidOperationException("--export-tag-job 与 --apply-tags 不能在同一进程中同时使用。");
            }

            _paths = dataDirectory is not null ? new AppPaths(dataDirectory) : new AppPaths();
            library = new LibraryService(_paths, new WindowsPropertyMetadataReader());
            await library.InitializeAsync();
            if (exportPath is not null)
            {
                var job = TaggingJobCodec.CreateJob(library, DateTimeOffset.Now);
                var fullExportPath = Path.GetFullPath(exportPath);
                Directory.CreateDirectory(Path.GetDirectoryName(fullExportPath)!);
                var json = JsonSerializer.Serialize(job, TaggingJobCodec.JsonOptions);
                await File.WriteAllTextAsync(fullExportPath, json, new UTF8Encoding(false));
                report = new
                {
                    ok = true,
                    command = "export-tag-job",
                    jobPath = fullExportPath,
                    imageCount = job.Images.Count,
                    typeCount = job.Types.Count,
                    libraryVersion = job.LibraryVersion
                };
            }
            else
            {
                var fullResultPath = Path.GetFullPath(applyPath!);
                var json = await File.ReadAllTextAsync(fullResultPath, Encoding.UTF8);
                var document = JsonSerializer.Deserialize<TaggingResultDocument>(json, TaggingJobCodec.JsonOptions)
                               ?? throw new InvalidDataException("结果文件为空或格式错误。");
                var errors = new List<string>();
                var suggestions = TaggingJobCodec.ToSuggestions(document, library.TagLibrary, errors);
                if (errors.Count > 0)
                {
                    throw new InvalidDataException("结果校验失败：\n" + string.Join("\n", errors));
                }

                var applied = await library.ApplyAiTagSuggestionsAsync(suggestions);
                report = new
                {
                    ok = true,
                    command = "apply-tags",
                    resultPath = fullResultPath,
                    applied = applied.AppliedCount,
                    replacedAi = applied.AppliedCount,
                    skippedManual = applied.SkippedManualCount,
                    unknown = applied.UnknownCount,
                    libraryVersion = library.TagLibrary.Version
                };
            }
        }
        catch (Exception ex)
        {
            exitCode = 1;
            report = new
            {
                ok = false,
                error = ex.Message,
                errorType = ex.GetType().Name
            };
            try
            {
                Console.Error.WriteLine(ex.Message);
            }
            catch (Exception)
            {
            }
        }
        finally
        {
            try
            {
                library?.Shutdown();
            }
            catch (Exception)
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(reportPath))
        {
            try
            {
                var fullReport = Path.GetFullPath(reportPath);
                Directory.CreateDirectory(Path.GetDirectoryName(fullReport)!);
                var json = JsonSerializer.Serialize(report, report.GetType(), TaggingJobCodec.JsonOptions);
                await File.WriteAllTextAsync(fullReport, json, new UTF8Encoding(false));
            }
            catch (Exception)
            {
                exitCode = 1;
            }
        }

        Shutdown(exitCode);
    }

    private static async Task SaveWindowPngAsync(Window window, string path)
    {
        window.UpdateLayout();
        await Task.Delay(80);
        var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(stream);
    }

    /// <summary>Developer/QA mode: renders the real WPF visual tree to PNG files without UI automation.</summary>
    private static async Task RunCaptureAsync(MainWindow window, AppViewModel viewModel, string captureDirectory)
    {
        try
        {
            await WaitUntilAsync(() => !viewModel.IsScanning && !viewModel.IsBackgroundCheckPending &&
                                      (viewModel.HasSelection || viewModel.Photos.Count == 0), 15000);
            await Task.Delay(1500);
            await SaveWindowPngAsync(window, Path.Combine(captureDirectory, "01-gallery.png"));
            if (viewModel.Photos.Count > 0)
            {
                var phone = viewModel.Photos.FirstOrDefault(p => p.FileName == "IMG_20250816_143200.jpg");
                if (phone is not null)
                {
                    viewModel.SelectPhoto(phone);
                    await Task.Delay(1700);
                    await SaveWindowPngAsync(window, Path.Combine(captureDirectory, "02-phone-metadata.png"));
                }

                viewModel.IsListView = true;
                await Task.Delay(1100);
                await SaveWindowPngAsync(window, Path.Combine(captureDirectory, "03-list.png"));
                viewModel.IsGridView = true;
                await Task.Delay(600);
                if (phone is not null)
                {
                    viewModel.SelectPhoto(phone);
                }

                await Task.Delay(1200);
                try
                {
                    var settingsWindow = new StorageSettingsWindow(viewModel) { Owner = window };
                    settingsWindow.Show();
                    await Task.Delay(350);
                    await SaveWindowPngAsync(settingsWindow, Path.Combine(captureDirectory, "06-storage-settings.png"));
                    settingsWindow.Close();
                    await Task.Delay(250);
                }
                catch (Exception ex)
                {
                    await File.WriteAllTextAsync(Path.Combine(captureDirectory, "settings-capture-error.log"), ex.ToString());
                }

                try
                {
                    var aiSettingsWindow = new AiSettingsWindow(viewModel) { Owner = window };
                    aiSettingsWindow.Show();
                    await Task.Delay(350);
                    await SaveWindowPngAsync(aiSettingsWindow, Path.Combine(captureDirectory, "07-ai-connections.png"));
                    aiSettingsWindow.Close();
                    await Task.Delay(250);
                }
                catch (Exception ex)
                {
                    await File.WriteAllTextAsync(Path.Combine(captureDirectory, "ai-settings-capture-error.log"), ex.ToString());
                }

                viewModel.OpenLightbox();
                await WaitUntilAsync(() => viewModel.IsLightboxOpen && !viewModel.IsLightboxLoading && viewModel.HasLightboxImage, 8000);
                await Task.Delay(500);
                await SaveWindowPngAsync(window, Path.Combine(captureDirectory, "04-lightbox.png"));
            }
        }
        catch (Exception ex)
        {
            try
            {
                Directory.CreateDirectory(captureDirectory);
                await File.WriteAllTextAsync(Path.Combine(captureDirectory, "capture-error.log"), ex.ToString());
            }
            catch (Exception)
            {
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task RunSelfTestAsync(MainWindow window, AppViewModel viewModel, string reportPath)
    {
        try
        {
            var timeout = System.Diagnostics.Stopwatch.StartNew();
            while (timeout.Elapsed < TimeSpan.FromSeconds(15) &&
                   (viewModel.IsScanning || viewModel.IsBackgroundCheckPending ||
                    !viewModel.HasSelection || !viewModel.HasPreviewImage))
            {
                await Task.Delay(150);
            }

            await Task.Delay(700);
            var result = new
            {
                app = "MeowGallery",
                timestamp = DateTimeOffset.Now,
                windowVisible = window.IsVisible,
                windowTitle = window.Title,
                windowWidth = window.ActualWidth,
                windowHeight = window.ActualHeight,
                photoCount = viewModel.Photos.Count,
                sourceCount = viewModel.Sources.Count - 1,
                hasSelection = viewModel.HasSelection,
                selectedFile = viewModel.SelectedPhoto?.FileName,
                captureTime = viewModel.SelectedPhoto?.CaptureDisplay,
                camera = viewModel.SelectedPhoto?.CameraDisplay,
                location = viewModel.SelectedPhoto?.LocationDisplay,
                dimensions = viewModel.SelectedPhoto?.DimensionsDisplay,
                previewLoaded = viewModel.HasPreviewImage,
                previewLoading = viewModel.IsPreviewLoading,
                previewError = viewModel.HasPreviewError,
                scanning = viewModel.IsScanning,
                backgroundCheckPending = viewModel.IsBackgroundCheckPending,
                storageReady = viewModel.IsStorageReady,
                dataLocation = viewModel.DataLocationDisplay,
                storeRevision = viewModel.StoreRevisionDisplay,
                startupCheckMode = viewModel.StartupMode.ToString(),
                storeIdShort = viewModel.StoreIdDisplay,
                indexSummary = viewModel.IndexSummary,
                cacheSummary = viewModel.CacheSummary
            };
            var full = Path.GetFullPath(reportPath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            try
            {
                await File.WriteAllTextAsync(Path.GetFullPath(reportPath), "SELF-TEST ERROR: " + ex);
            }
            catch (Exception)
            {
            }
        }
        finally
        {
            window.Close();
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            if (_paths is not null)
            {
                File.AppendAllText(
                    Path.Combine(_paths.ConfigRoot, "error.log"),
                    $"[{DateTime.Now:O}] {e.Exception}\n\n");
            }
        }
        catch (Exception)
        {
        }

        MessageBox.Show(
            "界面遇到一个未预期的问题，已记录到本地 error.log。\n如果界面显示异常，可以重新启动应用；原图不会受到影响。",
            "喵喵图库",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        e.Handled = true;
    }
}
