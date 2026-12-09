using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FruitShop.Services
{
    /// <summary>
    /// HostedService SIEM giám sát nền: định kỳ đọc log tập trung, đánh giá mối đe dọa
    /// và kích hoạt tự động chặn (SOAR) khi phát hiện tấn công xác thực (Chương 14).
    /// </summary>
    public sealed class SiemBackgroundMonitorService : BackgroundService
    {
        private readonly SiemCorrelationService _siemService;
        private readonly ILogger<SiemBackgroundMonitorService> _logger;

        public SiemBackgroundMonitorService(
            SiemCorrelationService siemService,
            ILogger<SiemBackgroundMonitorService> logger)
        {
            _siemService = siemService;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var result = await _siemService.RunCorrelationScanAsync(autoBlockEnabled: true, triggeredBy: "SiemAutoMonitor");
                    if (result.AlertsGenerated > 0)
                    {
                        _logger.LogWarning("SIEM Scan: {Summary}", result.Summary);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Lỗi chạy SIEM Background Monitor.");
                }

                await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
            }
        }
    }
}
