using System.Management;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClinicSaaS.API.Services
{
    public class LicenseService : ILicenseService
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<LicenseService> _logger;
        private readonly string _cachePath;
        private readonly object _lock = new();
        private LicenseCache _cache;

        private class LicenseCache
        {
            // ✅ true فقط بعد نجاح /activate فعلي — غير ذلك، الـ DEK موجود
            // ومُولَّد محلياً (للتشفير الفوري) لكن بلا ترخيص فعلي مرتبط بعد
            public bool Activated { get; set; }
            public string LicenseKey { get; set; } = "";
            public string CentralServerUrl { get; set; } = "";
            public bool IsActive { get; set; }
            public int MaxUsers { get; set; }
            public int MaxDoctors { get; set; }
            public int MaxPatients { get; set; }
            public int MaxDailyMessages { get; set; }
            public string? HardwareFingerprint { get; set; }
            public string DataKeyBase64 { get; set; } = "";
        }

        public LicenseService(IHttpClientFactory httpClientFactory, ILogger<LicenseService> logger)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;

            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Cura");
            Directory.CreateDirectory(dir);
            _cachePath = Path.Combine(dir, "license.cache");

            _cache = LoadFromDisk() ?? CreateFreshLocalCache();
        }

        private HttpClient Http => _httpClientFactory.CreateClient("license");

        public bool IsActivated => _cache.Activated;
        public bool IsActive => _cache.IsActive;
        public int MaxUsers => _cache.MaxUsers;
        public int MaxDoctors => _cache.MaxDoctors;
        public int MaxPatients => _cache.MaxPatients;
        public int MaxDailyMessages => _cache.MaxDailyMessages;
        public string? HardwareFingerprint => _cache.HardwareFingerprint;
        public byte[]? DataKey => string.IsNullOrEmpty(_cache.DataKeyBase64) ? null : Convert.FromBase64String(_cache.DataKeyBase64);

        // ✅ أول تشغيل على الإطلاق (لا يوجد ملف كاش بعد) — نولّد مفتاح تشفير
        // محلي فوراً، مستقل تماماً عن أي تفعيل، لأن التشفير بـ OnModelCreating
        // يحتاج مفتاحاً جاهزاً من أول EnsureCreated حتى لو العيادة لم تُدخل
        // كود الترخيص بعد
        private LicenseCache CreateFreshLocalCache()
        {
            var fresh = new LicenseCache
            {
                Activated = false,
                IsActive = false,
                DataKeyBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            };
            SaveToDisk(fresh);
            return fresh;
        }

        public async Task<(bool Success, string? Error)> ActivateAsync(string licenseKey, string centralServerUrl)
        {
            try
            {
                var fingerprint = ComputeHardwareFingerprint();
                // ✅ نرسل مفتاحنا المحلي الحالي (مُولَّد مسبقاً من أول تشغيل) —
                // السيرفر يوثّقه أول مرة فقط، أو يرجّع لنا مفتاحاً موثَّقاً
                // أقدم لو هذا جهاز استعادة (انظر تعليق ActivationController)
                var body = JsonSerializer.Serialize(new { licenseKey, hardwareFingerprint = fingerprint, dataKeyBase64 = _cache.DataKeyBase64 });
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                var resp = await Http.PostAsync($"{centralServerUrl.TrimEnd('/')}/api/activation/activate", content);

                if (!resp.IsSuccessStatusCode)
                {
                    var errBody = await resp.Content.ReadAsStringAsync();
                    return (false, $"فشل التفعيل ({(int)resp.StatusCode}): {errBody}");
                }

                var json = await resp.Content.ReadFromJsonAsync<ActivateResponse>();
                if (json == null) return (false, "استجابة غير صالحة من سيرفر التفعيل");

                var cache = new LicenseCache
                {
                    Activated = true,
                    LicenseKey = licenseKey,
                    CentralServerUrl = centralServerUrl,
                    IsActive = true,
                    MaxUsers = json.maxUsers,
                    MaxDoctors = json.maxDoctors,
                    MaxPatients = json.maxPatients,
                    MaxDailyMessages = json.maxDailyMessages,
                    HardwareFingerprint = fingerprint,
                    // ✅ المفتاح النهائي المعتمَد هو ما يرجعه السيرفر دائماً —
                    // عادة نفس مفتاحنا المحلي، إلا بحالة الاستعادة بعد تعطل
                    // جهاز قديم (يرجّع مفتاحه الموثَّق مسبقاً بدل مفتاحنا الجديد)
                    DataKeyBase64 = string.IsNullOrEmpty(json.dataKey) ? _cache.DataKeyBase64 : json.dataKey,
                };

                SaveToDisk(cache);
                lock (_lock) { _cache = cache; }

                return (true, null);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "License activation failed");
                return (false, "تعذّر الاتصال بسيرفر التفعيل — تحقّق من الإنترنت وحاول مجدداً");
            }
        }

        public async Task SyncAsync()
        {
            LicenseCache current;
            lock (_lock) { current = _cache; }
            if (!current.Activated) return; // لم يتم التفعيل أصلاً بعد

            try
            {
                var body = JsonSerializer.Serialize(new { licenseKey = current.LicenseKey, hardwareFingerprint = current.HardwareFingerprint });
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                var resp = await Http.PostAsync($"{current.CentralServerUrl.TrimEnd('/')}/api/activation/sync", content);
                if (!resp.IsSuccessStatusCode) return; // best-effort — لا نعتبره خطأ

                var json = await resp.Content.ReadFromJsonAsync<SyncResponse>();
                if (json == null) return;

                current.IsActive = json.isActive;
                current.MaxUsers = json.maxUsers;
                current.MaxDoctors = json.maxDoctors;
                current.MaxPatients = json.maxPatients;
                current.MaxDailyMessages = json.maxDailyMessages;

                SaveToDisk(current);
                lock (_lock) { _cache = current; }
            }
            catch (Exception ex)
            {
                // ✅ best-effort — الإنترنت قد لا يكون متوفراً بالعيادة الآن، وهذا
                // متوقع ومقبول تماماً حسب تصميمنا؛ لا نُفشل أي شيء محلياً
                _logger.LogDebug(ex, "License sync skipped (likely offline)");
            }
        }

        private LicenseCache? LoadFromDisk()
        {
            try
            {
                if (!File.Exists(_cachePath)) return null;
                var protectedBytes = File.ReadAllBytes(_cachePath);
                var json = System.Security.Cryptography.ProtectedData.Unprotect(
                    protectedBytes, null, System.Security.Cryptography.DataProtectionScope.LocalMachine);
                return JsonSerializer.Deserialize<LicenseCache>(json);
            }
            catch (Exception ex)
            {
                // ✅ ملف تالف أو مشفّر بجهاز مختلف (نسخ غير مصرَّح به) — نتعامل
                // معه كغير مفعَّل (مفتاح جديد يُولَّد بـ CreateFreshLocalCache)،
                // لا نكسر إقلاع التطبيق إطلاقاً
                _logger.LogWarning(ex, "Could not read local license cache — treating as not activated");
                return null;
            }
        }

        private void SaveToDisk(LicenseCache cache)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(cache);
            // ✅ DPAPI مرتبط بهذا الجهاز بالذات — نسخ هذا الملف لجهاز آخر يجعله
            // غير قابل للقراءة إطلاقاً (هذا هو المطلوب فعلاً لمنع نقل النسخة بدون تفعيل رسمي)
            var protectedBytes = System.Security.Cryptography.ProtectedData.Protect(
                json, null, System.Security.Cryptography.DataProtectionScope.LocalMachine);
            File.WriteAllBytes(_cachePath, protectedBytes);
        }

        private static string ComputeHardwareFingerprint()
        {
            string diskSerial = "", boardUuid = "", mac = "";

            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT SerialNumber FROM Win32_DiskDrive");
                foreach (var obj in searcher.Get())
                {
                    diskSerial = obj["SerialNumber"]?.ToString()?.Trim() ?? "";
                    if (!string.IsNullOrEmpty(diskSerial)) break;
                }
            }
            catch { /* بيئة بلا WMI (نادر) — نكمل ببصمة أضعف بدل ما نفشل بالكامل */ }

            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT UUID FROM Win32_ComputerSystemProduct");
                foreach (var obj in searcher.Get())
                {
                    boardUuid = obj["UUID"]?.ToString()?.Trim() ?? "";
                    if (!string.IsNullOrEmpty(boardUuid)) break;
                }
            }
            catch { }

            try
            {
                var nic = NetworkInterface.GetAllNetworkInterfaces()
                    .FirstOrDefault(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.OperationalStatus == OperationalStatus.Up);
                mac = nic?.GetPhysicalAddress()?.ToString() ?? "";
            }
            catch { }

            var combined = $"{diskSerial}|{boardUuid}|{mac}";
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(combined));
            return Convert.ToHexString(hash);
        }

        private class ActivateResponse
        {
            public string dataKey { get; set; } = "";
            public int maxUsers { get; set; }
            public int maxDoctors { get; set; }
            public int maxPatients { get; set; }
            public int maxDailyMessages { get; set; }
        }

        private class SyncResponse
        {
            public bool isActive { get; set; }
            public int maxUsers { get; set; }
            public int maxDoctors { get; set; }
            public int maxPatients { get; set; }
            public int maxDailyMessages { get; set; }
        }
    }
}
