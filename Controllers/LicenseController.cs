using ClinicSaaS.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ClinicSaaS.API.Controllers
{
    // ✅ نسخة on-premise فقط — شاشة "التفعيل" بالواجهة المحلية تستدعي هذا
    // الكونترولر، وهو من يستدعي سيرفر التفعيل المركزي بدوره (ActivationController
    // بسيرفر السحابة). غير موجود عملياً بنسخة الويب — ILicenseService غير
    // مُسجَّل بـ DI بذاك الوضع، فيبقى null هنا دائماً ونرجع 404 بدل أي استثناء
    [ApiController]
    [Route("api/license")]
    [AllowAnonymous]
    public class LicenseController : ControllerBase
    {
        private readonly ILicenseService? _licenseService;
        private readonly IConfiguration _config;

        public LicenseController(IConfiguration config, ILicenseService? licenseService = null)
        {
            _config = config;
            _licenseService = licenseService;
        }

        [HttpGet("status")]
        public ActionResult Status()
        {
            if (_licenseService == null) return NotFound();
            return Ok(new
            {
                isActivated = _licenseService.IsActivated,
                isActive = _licenseService.IsActive,
                maxUsers = _licenseService.MaxUsers,
                maxDoctors = _licenseService.MaxDoctors,
                maxPatients = _licenseService.MaxPatients,
                maxDailyMessages = _licenseService.MaxDailyMessages,
            });
        }

        public class ActivateRequest
        {
            public string LicenseKey { get; set; } = default!;
        }

        [HttpPost("activate")]
        public async Task<ActionResult> Activate([FromBody] ActivateRequest req)
        {
            if (_licenseService == null) return NotFound();

            var centralServerUrl = _config["Deployment:ActivationServerUrl"];
            if (string.IsNullOrEmpty(centralServerUrl))
                return StatusCode(500, "Deployment:ActivationServerUrl غير مضبوط");

            // ✅ لو هذا جهاز استعادة (مفتاح تشفير مختلف يرجعه السيرفر — انظر
            // ActivationController)، نموذج EF المبني مسبقاً بهذا التشغيل لا
            // يتحدّث بمفتاح جديد تلقائياً أثناء عمل التطبيق، فنطلب من الواجهة
            // إعادة تشغيل التطبيق (إيقاف وتشغيل الخدمة) ليُطبَّق المفتاح
            // الصحيح على بيانات المرضى المُستعادة قبل أي قراءة/كتابة عليها
            var keyBeforeActivation = _licenseService.DataKey;
            var (success, error) = await _licenseService.ActivateAsync(req.LicenseKey, centralServerUrl);
            if (!success) return BadRequest(error);
            var restartRequired = keyBeforeActivation == null
                || !keyBeforeActivation.SequenceEqual(_licenseService.DataKey ?? Array.Empty<byte>());

            return Ok(new
            {
                restartRequired,
                maxUsers = _licenseService.MaxUsers,
                maxDoctors = _licenseService.MaxDoctors,
                maxPatients = _licenseService.MaxPatients,
                maxDailyMessages = _licenseService.MaxDailyMessages,
            });
        }
    }
}
