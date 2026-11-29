namespace ClinicSaaS.API.Services
{
    // ✅ نسخة on-premise فقط (مُسجَّلة بـ Program.cs فقط عند Deployment:Mode=
    // OnPremise) — نداء دوري "best-effort" لسيرفر التفعيل المركزي كل ما توفّر
    // إنترنت، بنفس نمط BackupBackgroundService. لا يُفشل أي شيء محلياً عند
    // غياب الاتصال — هذا هو المطلوب تماماً حسب ما اتفقنا عليه مع العيادة
    public class LicenseSyncBackgroundService : BackgroundService
    {
        private readonly IServiceProvider _services;
        private readonly ILogger<LicenseSyncBackgroundService> _logger;

        public LicenseSyncBackgroundService(IServiceProvider services, ILogger<LicenseSyncBackgroundService> logger)
        {
            _services = services;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("License Sync Background Service started (best-effort, every 6 hours)");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _services.CreateScope();
                    var license = scope.ServiceProvider.GetRequiredService<ILicenseService>();
                    await license.SyncAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "License sync tick skipped");
                }

                await Task.Delay(TimeSpan.FromHours(6), stoppingToken);
            }
        }
    }
}
