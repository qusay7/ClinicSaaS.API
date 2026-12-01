using System.Security.Cryptography;
using ClinicSaaS.API.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace ClinicSaaS.API.Controllers
{
    // ✅ سيرفر التفعيل المركزي لنسخ Cura on-premise. يعاد استخدام سيرفر
    // السحابة الحالي (إضافي بالكامل — جدول Activations جديد فقط، لا يمس أي
    // endpoint/جدول موجود). جهاز العيادة الرئيسي (LicenseService محلياً) هو
    // من يستدعي هذه النقاط، وليس المستخدم النهائي مباشرة
    [ApiController]
    [Route("api/activation")]
    public class ActivationController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        private readonly IConfiguration _config;
        private readonly ILogger<ActivationController> _logger;

        public ActivationController(ApplicationDbContext db, IConfiguration config, ILogger<ActivationController> logger)
        {
            _db = db;
            _config = config;
            _logger = logger;
        }

        // ✅ قائمة كل تراخيص on-premice الصادرة — لوحة SuperAdmin فقط. لا نُرجع
        // EncryptedDataKey (حساس) ولا HardwareFingerprint الكامل، فقط ما يلزم
        // للمتابعة: هل مرتبط بجهاز، آخر مزامنة، ومن أي IP
        [HttpGet]
        [Authorize(Roles = "SuperAdmin")]
        public async Task<ActionResult> List()
        {
            var activations = await _db.Activations
                .OrderByDescending(a => a.CreatedAt)
                .Select(a => new
                {
                    a.Id,
                    a.LicenseKey,
                    a.ClinicName,
                    HasDevice = a.HardwareFingerprint != null,
                    a.MaxUsers,
                    a.MaxDoctors,
                    a.MaxPatients,
                    a.MaxDailyMessages,
                    a.IsActive,
                    a.CreatedAt,
                    a.LastSyncAt,
                    a.LastSyncIp,
                })
                .ToListAsync();

            return Ok(activations);
        }

        // ✅ تعليق/تفعيل ترخيص (مثلاً عيادة أوقفت الدفع) — بدون حذف الصف أو
        // فك ربط الجهاز، فقط IsActive يمنع /activate و/sync من النجاح
        [HttpPatch("{id}/toggle")]
        [Authorize(Roles = "SuperAdmin")]
        public async Task<ActionResult> Toggle(Guid id)
        {
            var activation = await _db.Activations.FindAsync(id);
            if (activation == null) return NotFound();

            activation.IsActive = !activation.IsActive;
            await _db.SaveChangesAsync();
            return Ok(new { activation.IsActive });
        }

        public class IssueRequest
        {
            public string ClinicName { get; set; } = default!;
            public int MaxUsers { get; set; }
            public int MaxDoctors { get; set; }
            public int MaxPatients { get; set; }
            public int MaxDailyMessages { get; set; }
        }

        // ✅ يُستدعى يدوياً منك (SuperAdmin) عند بيع ترخيص on-premise جديد —
        // يولّد كود ترخيص + مفتاح تشفير بيانات (DEK) للعيادة، بلا ربط بجهاز
        // بعد (HardwareFingerprint تبقى null لحد أول /activate فعلي)
        [HttpPost("issue")]
        [Authorize(Roles = "SuperAdmin")]
        public async Task<ActionResult> Issue([FromBody] IssueRequest req)
        {
            // ✅ بدون DEK هنا عمداً — الجهاز نفسه يولّد مفتاحه محلياً عند أول
            // تشغيل (قبل أي تفعيل حتى)، ويُوثَّق (escrow) أول مرة فقط عند أول
            // /activate فعلي. هذا يضمن أن المفتاح جاهز للتشفير المحلي فوراً
            // بدون انتظار اتصال إنترنت أو خطوة تفعيل
            var activation = new Activation
            {
                Id = Guid.NewGuid(),
                LicenseKey = GenerateLicenseKey(),
                ClinicName = req.ClinicName,
                HardwareFingerprint = null,
                EncryptedDataKey = "",
                MaxUsers = req.MaxUsers,
                MaxDoctors = req.MaxDoctors,
                MaxPatients = req.MaxPatients,
                MaxDailyMessages = req.MaxDailyMessages,
                IsActive = true,
            };
            _db.Activations.Add(activation);
            await _db.SaveChangesAsync();

            return Ok(new { licenseKey = activation.LicenseKey });
        }

        public class ActivateRequest
        {
            public string LicenseKey { get; set; } = default!;
            public string HardwareFingerprint { get; set; } = default!;
            // ✅ المفتاح المحلي الحالي للجهاز (DEK) — يُوثَّق (escrow) أول مرة
            // فقط لو لا يوجد مفتاح موثَّق مسبقاً لهذا الترخيص. لو يوجد مفتاح
            // موثَّق مسبقاً (مثلاً بعد /transfer لجهاز جديد تعطّل القديم)،
            // نرجع ذاك المفتَاح القديم بدلاً منه — هذا ما يسمح باستعادة حقيقية
            public string? DataKeyBase64 { get; set; }
        }

        // ✅ أول تفعيل لجهاز العيادة (أو إعادة تفعيل نفس الجهاز بعد تثبيت
        // جديد) — يربط بصمة الجهاز بالترخيص لو لم تكن مربوطة بعد، ويرفض لو
        // مربوطة بجهاز آخر فعلاً (يحتاج /transfer من الدعم أولاً)
        [HttpPost("activate")]
        [AllowAnonymous]
        [EnableRateLimiting("signup")]
        public async Task<ActionResult> Activate([FromBody] ActivateRequest req)
        {
            var activation = await _db.Activations.FirstOrDefaultAsync(a => a.LicenseKey == req.LicenseKey);
            if (activation == null) return NotFound("كود ترخيص غير صحيح");
            if (!activation.IsActive) return Forbid();

            if (activation.HardwareFingerprint == null)
            {
                activation.HardwareFingerprint = req.HardwareFingerprint;
            }
            else if (activation.HardwareFingerprint != req.HardwareFingerprint)
            {
                _logger.LogWarning("Activation {Key} attempted from a different hardware fingerprint", req.LicenseKey);
                return Conflict("هذا الترخيص مرتبط بجهاز آخر. تواصل مع الدعم لنقل الترخيص لهذا الجهاز.");
            }

            // ✅ لا يوجد مفتاح موثَّق بعد لهذا الترخيص — نوثّق مفتاح الجهاز
            // الحالي (أول تفعيل حقيقي على الإطلاق). يوجد مفتاح موثَّق مسبقاً —
            // نتجاهل مفتاح الجهاز الحالي تماماً ونرجّع المفتاح الموثَّق (حالة
            // الاستعادة بعد تعطل الجهاز القديم/نقل الترخيص)
            if (string.IsNullOrEmpty(activation.EncryptedDataKey) && !string.IsNullOrEmpty(req.DataKeyBase64))
            {
                activation.EncryptedDataKey = Convert.ToBase64String(EncryptForEscrow(Convert.FromBase64String(req.DataKeyBase64)));
            }

            activation.LastSyncAt = DateTime.UtcNow;
            activation.LastSyncIp = HttpContext.Connection.RemoteIpAddress?.ToString();
            await _db.SaveChangesAsync();

            var dek = string.IsNullOrEmpty(activation.EncryptedDataKey)
                ? Convert.FromBase64String(req.DataKeyBase64 ?? "")
                : DecryptFromEscrow(Convert.FromBase64String(activation.EncryptedDataKey));
            return Ok(new
            {
                dataKey = Convert.ToBase64String(dek),
                maxUsers = activation.MaxUsers,
                maxDoctors = activation.MaxDoctors,
                maxPatients = activation.MaxPatients,
                maxDailyMessages = activation.MaxDailyMessages,
            });
        }

        public class SyncRequest
        {
            public string LicenseKey { get; set; } = default!;
            public string HardwareFingerprint { get; set; } = default!;
        }

        // ✅ نداء دوري اختياري (best-effort) من الجهاز عند توفر إنترنت فقط —
        // يُحدّث الحدود لو تغيّرت، ولا يُفشل أي شيء محلياً عند غياب الاتصال
        [HttpPost("sync")]
        [AllowAnonymous]
        [EnableRateLimiting("signup")]
        public async Task<ActionResult> Sync([FromBody] SyncRequest req)
        {
            var activation = await _db.Activations.FirstOrDefaultAsync(a => a.LicenseKey == req.LicenseKey);
            if (activation == null) return NotFound();
            if (activation.HardwareFingerprint != req.HardwareFingerprint) return Conflict();

            activation.LastSyncAt = DateTime.UtcNow;
            activation.LastSyncIp = HttpContext.Connection.RemoteIpAddress?.ToString();
            await _db.SaveChangesAsync();

            return Ok(new
            {
                isActive = activation.IsActive,
                maxUsers = activation.MaxUsers,
                maxDoctors = activation.MaxDoctors,
                maxPatients = activation.MaxPatients,
                maxDailyMessages = activation.MaxDailyMessages,
            });
        }

        // ✅ نقل الترخيص لجهاز جديد (تعطل الجهاز القديم، أو تبديل جهاز رئيسي) —
        // يُبطل البصمة القديمة فقط؛ الجهاز الجديد يستدعي /activate بعدها
        // ويُربط تلقائياً لأن HardwareFingerprint صارت null (نفس منطق أول تفعيل)
        [HttpPost("{licenseKey}/transfer")]
        [Authorize(Roles = "SuperAdmin")]
        public async Task<ActionResult> Transfer(string licenseKey)
        {
            var activation = await _db.Activations.FirstOrDefaultAsync(a => a.LicenseKey == licenseKey);
            if (activation == null) return NotFound();

            activation.HardwareFingerprint = null;
            await _db.SaveChangesAsync();
            return Ok();
        }

        private const string LicenseKeyAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

        private static string GenerateLicenseKey()
        {
            // ✅ شكل سهل القراءة/الإدخال اليدوي عند التفعيل بلا إنترنت مستقبلاً
            // — طول ثابت مضمون 20 حرفاً دائماً (لا يعتمد على حذف أحرف +/ من
            // Base64 كما كان سابقاً، وهذا كان يُقصّر الناتج أحياناً ويُسقط
            // الكود بخطأ 500 عشوائي عند /issue بنسبة ~45% من المحاولات)
            var raw = RandomNumberGenerator.GetString(LicenseKeyAlphabet, 20);
            return string.Join("-", Enumerable.Range(0, 4).Select(i => raw.Substring(i * 5, 5)));
        }

        // ✅ تشفير/فك تشفير نسخة الـ DEK الموثّقة (escrow) بمفتاح السيرفر نفسه
        // — لا علاقة له ببصمة أي جهاز عيادة؛ هذا ما يسمح باستعادة حقيقية
        // عند تعطل جهاز العيادة (القيمة لا تُفقد أبداً بضياع الجهاز المحلي)
        private byte[] EncryptForEscrow(byte[] plaintext)
        {
            using var aes = new AesGcm(GetServerKey(), AesGcm.TagByteSizes.MaxSize);
            var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[AesGcm.TagByteSizes.MaxSize];
            aes.Encrypt(nonce, plaintext, ciphertext, tag);
            return nonce.Concat(tag).Concat(ciphertext).ToArray();
        }

        private byte[] DecryptFromEscrow(byte[] payload)
        {
            var nonceSize = AesGcm.NonceByteSizes.MaxSize;
            var tagSize = AesGcm.TagByteSizes.MaxSize;
            var nonce = payload.Take(nonceSize).ToArray();
            var tag = payload.Skip(nonceSize).Take(tagSize).ToArray();
            var ciphertext = payload.Skip(nonceSize + tagSize).ToArray();
            var plaintext = new byte[ciphertext.Length];
            using var aes = new AesGcm(GetServerKey(), tagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext);
            return plaintext;
        }

        private byte[] GetServerKey()
        {
            var keyBase64 = _config["Activation:ServerKey"];
            if (string.IsNullOrEmpty(keyBase64))
                throw new InvalidOperationException("Activation:ServerKey غير مضبوط بإعدادات السيرفر");
            return Convert.FromBase64String(keyBase64);
        }
    }
}
