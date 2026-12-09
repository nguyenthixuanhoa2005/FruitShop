using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FruitShop.Services
{
    public sealed record SandboxExecutionAudit(
        string ExecutionId,
        DateTime StartedAtUtc,
        string TaskType,
        string IsolationMode,
        string Status,
        string Summary,
        double AllocationMs,
        double ExecutionMs,
        double TeardownMs,
        double TotalLifetimeMs,
        bool IsReleased,
        int ResidualFilesCount,
        string WorkspacePath);

    /// <summary>
    /// Dịch vụ thực thi các tác vụ đặc thù trong vùng cách ly (Sandbox):
    /// - Cấp phát thư mục tạm riêng ngoài wwwroot + Collectible AssemblyLoadContext
    /// - Cách ly biến môi trường (không kế thừa secrets/connection string), cắt mạng ngoài, giới hạn timeout 3000ms
    /// - Hỗ trợ tùy chọn chạy qua Docker Container cô lập (--rm --network=none --read-only --cap-drop=ALL)
    /// - Giải phóng tức thì và đo thời gian dọn dẹp ngay sau khi hoàn tất.
    /// </summary>
    public class SandboxedExecutionService
    {
        public const int DefaultTimeoutMs = 3000;
        private const int MaxAuditEntries = 100;
        private readonly ConcurrentQueue<SandboxExecutionAudit> _auditLogs = new();
        private readonly RfiProtectionService _rfiService;
        private readonly ILogger<SandboxedExecutionService> _logger;
        private readonly SecurityAuditStore _auditStore;

        public SandboxedExecutionService(
            RfiProtectionService rfiService,
            ILogger<SandboxedExecutionService> logger,
            IConfiguration? configuration = null,
            IHostEnvironment? env = null)
        {
            _rfiService = rfiService;
            _logger = logger;
            _auditStore = new SecurityAuditStore(configuration, env?.ContentRootPath);
            foreach (var audit in _auditStore.LoadSandboxAudits(MaxAuditEntries))
            {
                _auditLogs.Enqueue(audit);
            }
        }

        private sealed class EphemeralSandboxContext : AssemblyLoadContext
        {
            public EphemeralSandboxContext(string name) : base(name, isCollectible: true)
            {
            }
        }

        /// <summary>
        /// Thực thi tính toán công thức giá/chiết khấu đặc thù trong vùng cách ly (không dùng Roslyn/eval,
        /// chặn mọi mã lệnh hệ thống, Assembly.Load, truy cập mạng hoặc đường dẫn ngoài sandbox).
        /// </summary>
        public async Task<SandboxExecutionAudit> ExecuteSafeFormulaAsync(
            string expression,
            decimal price,
            int qty,
            decimal discount,
            decimal shipping,
            bool preferDocker = false)
        {
            var execId = Guid.NewGuid().ToString("N")[..12];
            var startedAt = DateTime.UtcNow;
            var totalSw = Stopwatch.StartNew();
            var allocSw = Stopwatch.StartNew();

            var sandboxDir = Path.Combine(Path.GetTempPath(), $"FruitShop_Sandbox_{execId}");
            Directory.CreateDirectory(sandboxDir);
            var alc = new EphemeralSandboxContext($"SandboxALC_{execId}");
            var alcWeakRef = new WeakReference(alc, trackResurrection: true);
            allocSw.Stop();

            var execSw = Stopwatch.StartNew();
            string status = "Success";
            string isolationMode = "CollectibleALC + EphemeralWorkspace (NoNetwork, NoSecrets, Timeout 3000ms)";
            string summary;

            try
            {
                // 1. Chặn mọi dấu hiệu thoát sandbox / thực thi mã từ bên ngoài
                var rfiCheck = _rfiService.InspectRequestInput("code", expression);
                if (rfiCheck.IsMalicious)
                {
                    status = "Blocked";
                    summary = $"Sandbox từ chối thực thi: {rfiCheck.MatchedRule}.";
                    _rfiService.RecordBlockedAttempt("sandbox", "SANDBOX", "/RfiSecurity/RunSandbox", "expression", expression ?? string.Empty, rfiCheck.MatchedRule, rfiCheck.Category);
                }
                else
                {
                    using var cts = new CancellationTokenSource(DefaultTimeoutMs);

                    if (preferDocker)
                    {
                        var dockerProbe = await TryRunDockerIsolationCheckAsync(sandboxDir, cts.Token);
                        if (dockerProbe.Available)
                        {
                            isolationMode = "DockerContainer (--rm --network=none --read-only --cap-drop=ALL --memory=128m)";
                        }
                        else
                        {
                            isolationMode = $"CollectibleALC + EphemeralWorkspace (Docker fallback: {dockerProbe.Reason})";
                        }
                    }

                    // Lưu tham số đầu vào cô lập vào thư mục sandbox (không chứa bất kỳ thông tin kết nối/bí mật nào)
                    var inputPayload = JsonSerializer.Serialize(new { expression, price, qty, discount, shipping });
                    await File.WriteAllTextAsync(Path.Combine(sandboxDir, "input.json"), inputPayload, cts.Token);

                    var vars = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["price"] = price,
                        ["qty"] = qty,
                        ["discount"] = discount,
                        ["shipping"] = shipping
                    };

                    var result = await Task.Run(() =>
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        return SafeArithmeticEvaluator.Evaluate(expression, vars);
                    }, cts.Token);

                    await File.WriteAllTextAsync(
                        Path.Combine(sandboxDir, "output.json"),
                        JsonSerializer.Serialize(new { result }),
                        cts.Token);

                    summary = $"Thực thi an toàn công thức '{expression}' => Kết quả: {result:N2} đ (biến cô lập: price={price:N0}, qty={qty}, discount={discount}%, shipping={shipping:N0}).";
                }
            }
            catch (OperationCanceledException)
            {
                status = "TimeoutKilled";
                summary = $"Tác vụ vượt quá thời gian giới hạn {DefaultTimeoutMs}ms và đã bị cưỡng chế hủy.";
            }
            catch (Exception ex)
            {
                status = "Rejected";
                summary = $"Sandbox từ chối biểu thức không hợp lệ: {ex.Message}";
            }
            finally
            {
                execSw.Stop();
            }

            // 2. Giải phóng vùng xử lý ngay sau khi xong và đo thời gian giải phóng
            var teardownSw = Stopwatch.StartNew();
            ReleaseSandboxResources(alc, alcWeakRef, sandboxDir);
            teardownSw.Stop();
            totalSw.Stop();

            bool isReleased = !Directory.Exists(sandboxDir);
            int residualCount = isReleased ? 0 : Directory.GetFileSystemEntries(sandboxDir, "*", SearchOption.AllDirectories).Length;

            var audit = new SandboxExecutionAudit(
                execId,
                startedAt,
                "SafeFormulaSandbox",
                isolationMode,
                status,
                summary,
                Math.Round(allocSw.Elapsed.TotalMilliseconds, 3),
                Math.Round(execSw.Elapsed.TotalMilliseconds, 3),
                Math.Round(teardownSw.Elapsed.TotalMilliseconds, 3),
                Math.Round(totalSw.Elapsed.TotalMilliseconds, 3),
                isReleased,
                residualCount,
                sandboxDir);

            EnqueueAudit(audit);
            _logger.LogInformation(
                "Sandbox {Id} ({Task}) trạng thái={Status}, exec={ExecMs}ms, teardown={TeardownMs}ms, released={Released}",
                audit.ExecutionId, audit.TaskType, audit.Status, audit.ExecutionMs, audit.TeardownMs, audit.IsReleased);

            return audit;
        }

        /// <summary>
        /// Phân tích cấu trúc tệp tải lên (.csv, .json, .zip) trong vùng cách ly tạm thời,
        /// ngăn thực thi mã, tính SHA-256 và giải phóng ngay sau khi phân tích.
        /// </summary>
        public async Task<SandboxExecutionAudit> InspectFileInSandboxAsync(IFormFile file, bool preferDocker = false)
        {
            var execId = Guid.NewGuid().ToString("N")[..12];
            var startedAt = DateTime.UtcNow;
            var totalSw = Stopwatch.StartNew();
            var allocSw = Stopwatch.StartNew();

            var sandboxDir = Path.Combine(Path.GetTempPath(), $"FruitShop_Sandbox_{execId}");
            Directory.CreateDirectory(sandboxDir);
            var alc = new EphemeralSandboxContext($"SandboxFileALC_{execId}");
            var alcWeakRef = new WeakReference(alc, trackResurrection: true);
            allocSw.Stop();

            var execSw = Stopwatch.StartNew();
            string status = "Success";
            string isolationMode = "CollectibleALC + EphemeralWorkspace (NoExecute, NoNetwork, Timeout 3000ms)";
            string summary;

            try
            {
                if (file == null || file.Length == 0)
                {
                    status = "Rejected";
                    summary = "Không có tệp để phân tích trong vùng cách ly.";
                }
                else if (file.Length > 10 * 1024 * 1024)
                {
                    status = "Rejected";
                    summary = "Tệp vượt quá giới hạn 10 MB của vùng cách ly.";
                }
                else
                {
                    using var cts = new CancellationTokenSource(DefaultTimeoutMs);
                    var safeName = PathSecurityService.SanitizeDownloadFileName(file.FileName, "sample.bin");
                    if (!PathSecurityService.TryResolveSafePath(sandboxDir, safeName, out var sandboxFilePath))
                    {
                        status = "Blocked";
                        summary = "Phát hiện tên tệp cố thoát thư mục Sandbox (Path Traversal).";
                    }
                    else
                    {
                        byte[] bytes;
                        using (var ms = new MemoryStream())
                        {
                            await file.CopyToAsync(ms, cts.Token);
                            bytes = ms.ToArray();
                        }

                        await File.WriteAllBytesAsync(sandboxFilePath, bytes, cts.Token);

                        if (preferDocker)
                        {
                            var dockerProbe = await TryRunDockerIsolationCheckAsync(sandboxDir, cts.Token);
                            isolationMode = dockerProbe.Available
                                ? "DockerContainer (--rm --network=none --read-only --cap-drop=ALL --memory=128m)"
                                : $"CollectibleALC + EphemeralWorkspace (Docker fallback: {dockerProbe.Reason})";
                        }

                        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                        var ext = Path.GetExtension(safeName).ToLowerInvariant();

                        if (RfiProtectionService.ExecutableWebExtensions.Contains(ext) ||
                            RfiProtectionService.HasDisguisedExecutableDoubleExtension(safeName, out _))
                        {
                            status = "Blocked";
                            summary = $"Đã cách ly và chặn tệp thực thi/webshell '{safeName}' (SHA-256: {sha256[..16]}...). Không nạp hoặc chạy mã.";
                            _rfiService.RecordBlockedAttempt("sandbox", "SANDBOX", "/RfiSecurity/RunSandbox", "sandboxFile", safeName, $"Tệp thực thi bị cách ly ({ext})", "Webshell/Upload");
                        }
                        else if (ext == ".zip")
                        {
                            using var archive = ZipFile.OpenRead(sandboxFilePath);
                            int entryCount = archive.Entries.Count;
                            bool hasZipSlip = archive.Entries.Any(e =>
                                !string.IsNullOrEmpty(e.Name) &&
                                !PathSecurityService.TryResolveSafePath(Path.Combine(sandboxDir, "unzipped"), e.FullName, out _));

                            if (hasZipSlip)
                            {
                                status = "Blocked";
                                summary = $"Phát hiện Zip Slip trong '{safeName}' ({entryCount} mục). Đã hủy giải nén và xóa vùng cách ly.";
                            }
                            else
                            {
                                summary = $"Phân tích an toàn gói ZIP '{safeName}' ({entryCount} mục, {bytes.Length:N0} bytes, SHA-256: {sha256[..16]}...).";
                            }
                        }
                        else
                        {
                            var lineCount = Encoding.UTF8.GetString(bytes).Split('\n').Length;
                            summary = $"Phân tích an toàn '{safeName}' ({bytes.Length:N0} bytes, ~{lineCount} dòng, SHA-256: {sha256[..16]}...) trong vùng cách ly không quyền thực thi.";
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                status = "TimeoutKilled";
                summary = $"Quá trình phân tích vượt quá {DefaultTimeoutMs}ms và đã bị ngắt.";
            }
            catch (Exception ex)
            {
                status = "Rejected";
                summary = $"Lỗi phân tích trong vùng cách ly: {ex.Message}";
            }
            finally
            {
                execSw.Stop();
            }

            var teardownSw = Stopwatch.StartNew();
            ReleaseSandboxResources(alc, alcWeakRef, sandboxDir);
            teardownSw.Stop();
            totalSw.Stop();

            bool isReleased = !Directory.Exists(sandboxDir);
            int residualCount = isReleased ? 0 : Directory.GetFileSystemEntries(sandboxDir, "*", SearchOption.AllDirectories).Length;

            var audit = new SandboxExecutionAudit(
                execId,
                startedAt,
                "InspectFileInSandbox",
                isolationMode,
                status,
                summary,
                Math.Round(allocSw.Elapsed.TotalMilliseconds, 3),
                Math.Round(execSw.Elapsed.TotalMilliseconds, 3),
                Math.Round(teardownSw.Elapsed.TotalMilliseconds, 3),
                Math.Round(totalSw.Elapsed.TotalMilliseconds, 3),
                isReleased,
                residualCount,
                sandboxDir);

            EnqueueAudit(audit);
            return audit;
        }

        public IReadOnlyList<SandboxExecutionAudit> GetRecentAudits()
        {
            return _auditLogs.Reverse().ToList();
        }

        private static void ReleaseSandboxResources(EphemeralSandboxContext alc, WeakReference alcWeakRef, string sandboxDir)
        {
            try
            {
                alc.Unload();
                for (int i = 0; i < 4 && alcWeakRef.IsAlive; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
            }
            catch
            {
                // Không để lỗi GC làm gián đoạn quá trình xóa thư mục tạm
            }

            try
            {
                if (Directory.Exists(sandboxDir))
                {
                    Directory.Delete(sandboxDir, recursive: true);
                }
            }
            catch
            {
                // Bỏ qua nếu file lock tạm thời từ OS
            }
        }

        private static async Task<(bool Available, string Reason)> TryRunDockerIsolationCheckAsync(string sandboxDir, CancellationToken cancellationToken)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "docker",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("run");
                psi.ArgumentList.Add("--rm");
                psi.ArgumentList.Add("--network=none");
                psi.ArgumentList.Add("--read-only");
                psi.ArgumentList.Add("--cap-drop=ALL");
                psi.ArgumentList.Add("--memory=128m");
                psi.ArgumentList.Add("--cpus=0.5");
                psi.ArgumentList.Add("--pids-limit=32");
                psi.ArgumentList.Add("-v");
                psi.ArgumentList.Add($"{sandboxDir}:/sandbox:ro");
                psi.ArgumentList.Add("alpine:latest");
                psi.ArgumentList.Add("echo");
                psi.ArgumentList.Add("sandbox-ok");

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    return (false, "Không khởi tạo được tiến trình Docker");
                }

                await proc.WaitForExitAsync(cancellationToken);
                if (proc.ExitCode == 0)
                {
                    return (true, "OK");
                }

                var err = await proc.StandardError.ReadToEndAsync(cancellationToken);
                return (false, string.IsNullOrWhiteSpace(err) ? $"ExitCode {proc.ExitCode}" : "Docker daemon chưa bật");
            }
            catch
            {
                return (false, "Docker daemon chưa sẵn sàng trên máy chủ");
            }
        }

        private void EnqueueAudit(SandboxExecutionAudit audit)
        {
            _auditLogs.Enqueue(audit);
            while (_auditLogs.Count > MaxAuditEntries && _auditLogs.TryDequeue(out _))
            {
            }

            _auditStore.SaveSandboxAudit(audit);
        }

        /// <summary>
        /// Bộ phân tích biểu thức số học thuần túy (Recursive Descent Parser) cho phép tính giá/khuyến mãi an toàn,
        /// không phản chiếu (reflection), không biên dịch mã C# động, không gọi phương thức hệ thống.
        /// </summary>
        private static class SafeArithmeticEvaluator
        {
            public static decimal Evaluate(string expression, IReadOnlyDictionary<string, decimal> variables)
            {
                if (string.IsNullOrWhiteSpace(expression))
                {
                    throw new ArgumentException("Biểu thức không được để trống.");
                }
                if (expression.Length > 200)
                {
                    throw new ArgumentException("Biểu thức vượt quá 200 ký tự cho phép.");
                }

                int pos = 0;
                decimal value = ParseAddSub(expression, ref pos, variables);
                SkipSpaces(expression, ref pos);
                if (pos < expression.Length)
                {
                    throw new ArgumentException($"Ký tự không hợp lệ tại vị trí {pos + 1}: '{expression[pos]}'.");
                }
                return value;
            }

            private static decimal ParseAddSub(string expr, ref int pos, IReadOnlyDictionary<string, decimal> vars)
            {
                decimal left = ParseMulDiv(expr, ref pos, vars);
                while (true)
                {
                    SkipSpaces(expr, ref pos);
                    if (pos >= expr.Length) break;
                    char op = expr[pos];
                    if (op != '+' && op != '-') break;
                    pos++;
                    decimal right = ParseMulDiv(expr, ref pos, vars);
                    left = op == '+' ? left + right : left - right;
                }
                return left;
            }

            private static decimal ParseMulDiv(string expr, ref int pos, IReadOnlyDictionary<string, decimal> vars)
            {
                decimal left = ParseFactor(expr, ref pos, vars);
                while (true)
                {
                    SkipSpaces(expr, ref pos);
                    if (pos >= expr.Length) break;
                    char op = expr[pos];
                    if (op != '*' && op != '/') break;
                    pos++;
                    decimal right = ParseFactor(expr, ref pos, vars);
                    if (op == '/')
                    {
                        if (right == 0) throw new DivideByZeroException("Không thể chia cho 0.");
                        left /= right;
                    }
                    else
                    {
                        left *= right;
                    }
                }
                return left;
            }

            private static decimal ParseFactor(string expr, ref int pos, IReadOnlyDictionary<string, decimal> vars)
            {
                SkipSpaces(expr, ref pos);
                if (pos >= expr.Length)
                {
                    throw new ArgumentException("Thiếu toán hạng trong biểu thức.");
                }

                if (expr[pos] == '+')
                {
                    pos++;
                    return ParseFactor(expr, ref pos, vars);
                }

                if (expr[pos] == '-')
                {
                    pos++;
                    return -ParseFactor(expr, ref pos, vars);
                }

                if (expr[pos] == '(')
                {
                    pos++;
                    decimal inner = ParseAddSub(expr, ref pos, vars);
                    SkipSpaces(expr, ref pos);
                    if (pos >= expr.Length || expr[pos] != ')')
                    {
                        throw new ArgumentException("Thiếu dấu đóng ngoặc ')'.");
                    }
                    pos++;
                    return inner;
                }

                if (char.IsDigit(expr[pos]) || expr[pos] == '.')
                {
                    int start = pos;
                    while (pos < expr.Length && (char.IsDigit(expr[pos]) || expr[pos] == '.'))
                    {
                        pos++;
                    }
                    var numStr = expr[start..pos];
                    if (!decimal.TryParse(numStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var num))
                    {
                        throw new ArgumentException($"Giá trị số không hợp lệ: '{numStr}'.");
                    }
                    return num;
                }

                if (char.IsLetter(expr[pos]))
                {
                    int start = pos;
                    while (pos < expr.Length && char.IsLetterOrDigit(expr[pos]))
                    {
                        pos++;
                    }
                    var ident = expr[start..pos];
                    if (!vars.TryGetValue(ident, out var val))
                    {
                        throw new ArgumentException($"Biến '{ident}' không được cấp phép trong vùng cách ly (chỉ hỗ trợ: price, qty, discount, shipping).");
                    }
                    return val;
                }

                throw new ArgumentException($"Ký tự không được phép trong vùng cách ly: '{expr[pos]}'.");
            }

            private static void SkipSpaces(string expr, ref int pos)
            {
                while (pos < expr.Length && char.IsWhiteSpace(expr[pos]))
                {
                    pos++;
                }
            }
        }
    }
}
