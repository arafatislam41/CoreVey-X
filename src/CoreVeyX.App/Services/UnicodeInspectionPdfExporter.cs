using System.Diagnostics;
using System.Text;
using System.IO;
using CoreVeyX.Core.Export;
using CoreVeyX.Core.Models;

namespace CoreVeyX.App.Services;

/// <summary>
/// Exports Unicode A4 PDF inspection reports (supporting full Bengali complex-script shaping via Nirmala UI + DirectWrite/HarfBuzz)
/// using the pre-installed Windows Edge headless PDF printer when available, falling back cleanly to the pure MIT PDF 1.4 writer.
/// Zero external copyleft/commercial NuGet dependencies; 100% offline.
/// </summary>
public static class UnicodeInspectionPdfExporter
{
    public static async Task<(string FilePath, bool UsedUnicodeShapedEngine)> ExportA4PdfAsync(
        string pdfPath,
        PcInspectionReport report,
        string languageCode = "en",
        CancellationToken ct = default,
        Func<string?>? renderer = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        string? dir = Path.GetDirectoryName(pdfPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        ct.ThrowIfCancellationRequested();
        bool bengali = languageCode.StartsWith("bn", StringComparison.OrdinalIgnoreCase);
        string? edgePath = (renderer ?? FindEdgeExecutable)();
        string failure = "Unicode PDF renderer unavailable.";
        if (!string.IsNullOrWhiteSpace(edgePath))
        {
            string temporaryPdf = Path.GetFullPath(pdfPath) + $".{Guid.NewGuid():N}.pdf";
            string tempHtml = Path.Combine(Path.GetTempPath(), $"sp_insp_{Guid.NewGuid():N}.html");
            string tempUserData = Path.Combine(Path.GetTempPath(), $"sp_edge_{Guid.NewGuid():N}");
            try
            {
                await InspectionPdfReportWriter.ExportHtmlAsync(tempHtml, report, ct, languageCode).ConfigureAwait(false);
                var uri = new Uri(tempHtml).AbsoluteUri;
                var psi = new ProcessStartInfo
                {
                    FileName = edgePath,
                    Arguments = $"--headless --disable-background-networking --disable-sync --no-first-run --disable-gpu --no-pdf-header-footer --user-data-dir=\"{tempUserData}\" --print-to-pdf=\"{temporaryPdf}\" \"{uri}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };

                using var proc = Process.Start(psi);
                if (proc is not null)
                {
                    var stdout = proc.StandardOutput.ReadToEndAsync(ct);
                    var stderr = proc.StandardError.ReadToEndAsync(ct);
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
                    try { await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException)
                    {
                        try { proc.Kill(entireProcessTree: true); } catch { }
                        ct.ThrowIfCancellationRequested();
                        throw new TimeoutException("PDF renderer timed out.");
                    }
                    await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                    if (proc.ExitCode == 0 && File.Exists(temporaryPdf))
                    {
                        var bytes = await File.ReadAllBytesAsync(temporaryPdf, ct).ConfigureAwait(false);
                        string content = Encoding.Latin1.GetString(bytes);
                        if (content.StartsWith("%PDF-", StringComparison.Ordinal) && content.TrimEnd().EndsWith("%%EOF", StringComparison.Ordinal)
                            && (!bengali || (content.Contains("/ToUnicode") &&
                                new[] { "Nirmala", "Bengali", "Vrinda", "Bangla" }.Any(f => content.Contains(f, StringComparison.OrdinalIgnoreCase)))))
                        {
                            File.Move(temporaryPdf, pdfPath, overwrite: true);
                            return (pdfPath, true);
                        }
                    }
                    failure = "Renderer produced no verifiable document or Bengali font mapping.";
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failure = ex.Message;
            }
            finally
            {
                try { File.Delete(temporaryPdf); } catch { }
                try { if (File.Exists(tempHtml)) File.Delete(tempHtml); } catch { }
                try { if (Directory.Exists(tempUserData)) Directory.Delete(tempUserData, recursive: true); } catch { }
            }
        }

        ct.ThrowIfCancellationRequested();
        if (bengali) throw new InvalidOperationException($"{failure} Use Unicode HTML for Bengali.");
        await InspectionPdfReportWriter.ExportPdfAsync(pdfPath, report, ct).ConfigureAwait(false);
        return (pdfPath, false);
    }

    public static string? FindEdgeExecutable()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Edge\Application\msedge.exe")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }
}
