using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FruitShop.Services
{
    /// <summary>
    /// Background Scheduler tự động thực thi rule sao lưu Daily / Weekly / Monthly,
    /// nén ZIP + đẩy Cloud và kiểm tra toàn vẹn phục hồi (Chương 13).
    /// </summary>
    public sealed class BackupSchedulerHostedService : BackgroundService
    {
        private readonly BackupRecoveryService _backupService;
        private readonly IConfiguration _configuration;
        private readonly ILogger<BackupSchedulerHostedService> _logger;

        public BackupSchedulerHostedService(
            BackupRecoveryService backupService,
            IConfiguration configuration,
            ILogger<BackupSchedulerHostedService> logger)
        {
            _backupService = backupService;
            _configuration = configuration;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Chờ ứng dụng khởi động hoàn tất
            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (_configuration.GetValue("BackupPolicy:Enabled", true))
                    {
                        var nowUtc = DateTime.UtcNow;
                        var schedules = await _backupService.GetSchedulesAsync();
                        foreach (var sched in schedules)
                        {
                            if (!sched.IsEnabled) continue;
                            if (sched.NextRunUtc.HasValue && sched.NextRunUtc.Value <= nowUtc)
                            {
                                _logger.LogInformation("Chạy lịch sao lưu tự động tier={Tier}", sched.Tier);
                                await _backupService.CreateBackupAsync(
                                    sched.Tier,
                                    "AutoScheduler",
                                    sched.PushToCloud,
                                    sched.AutoVerifyRestore);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Lỗi kiểm tra lịch sao lưu tự động.");
                }

                await Task.Delay(TimeSpan.FromMinutes(30), stoppingToken);
            }
        }
    }
}
