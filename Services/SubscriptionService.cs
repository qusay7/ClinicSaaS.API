using ClinicSaaS.API.Data;
using Microsoft.EntityFrameworkCore;

namespace ClinicSaaS.API.Services
{
    public class SubscriptionService
    {
        private readonly ApplicationDbContext _db;
        private readonly IConfiguration _config;
        private readonly ILicenseService? _licenseService;

        public SubscriptionService(ApplicationDbContext db, IConfiguration config, ILicenseService? licenseService = null)
        {
            _db = db;
            _config = config;
            _licenseService = licenseService;
        }


        // جلب الاشتراك النشط للعيادة (أو حدود الترخيص المحلي عند OnPremise)
        private async Task<Subscription?> GetActiveSubscription(Guid clinicId)
        {
            // ✅ نسخة on-premise — لا يوجد صف Subscriptions حيّ، الحدود تأتي من
            // الكاش المحلي (ILicenseService). نركّب كائناً مطابقاً بالشكل فقط
            // (لا يُحفَظ أبداً) حتى تبقى CanAddUser/CanAddDoctor/CanAddPatient
            // بلا أي تغيير — مسار الويب (Cloud) لا ينفّذ هذا الفرع إطلاقاً لأن
            // ILicenseService غير مُسجَّل أصلاً بذاك الوضع (تبقى null هنا)
            if (_config["Deployment:Mode"] == "OnPremise" && _licenseService != null)
            {
                if (!_licenseService.IsActivated || !_licenseService.IsActive) return null;

                return new Subscription
                {
                    IsActive = true,
                    EndDate = DateTime.MaxValue,
                    ExtraUserAllowance = 0,
                    Plan = new Plan
                    {
                        MaxUsers = _licenseService.MaxUsers,
                        MaxDoctors = _licenseService.MaxDoctors,
                        MaxPatients = _licenseService.MaxPatients,
                    },
                };
            }

            return await _db.Subscriptions
                .Include(s => s.Plan)
                .FirstOrDefaultAsync(s => s.ClinicId == clinicId && s.IsActive);
        }

        // هل يمكن إضافة مستخدم جديد؟
        public async Task<(bool CanAdd, string? Error)> CanAddUser(Guid clinicId)
        {
            var subscription = await GetActiveSubscription(clinicId);

            // ✅ بدون اشتراك — اسمح (للعيادات الجديدة)
            if (subscription == null)
                return (true, null);

            if (subscription.EndDate < DateTime.UtcNow)
                return (false, "انتهت صلاحية الاشتراك");

            if (subscription.Plan.MaxUsers == -1)
                return (true, null);

            // ✅ كان ناقص هذا الجزء بالكامل — الفحص كان يرجع "مسموح" دايماً بدون
            // ما يحسب عدد المستخدمين الحاليين أصلاً. نفس منطق CanAddDoctor/CanAddPatient
            var currentUsers = await _db.Users
                .CountAsync(u => u.ClinicId == clinicId && !u.IsDeleted && u.IsActive);

            // ✅ ExtraUserAllowance: استثناء متعمّد يحدده SuperAdmin فقط لهذي
            // العيادة بالذات (0 افتراضياً = بدون استثناء، يبقى الفحص بحد الخطة)
            var effectiveLimit = subscription.Plan.MaxUsers + subscription.ExtraUserAllowance;
            if (currentUsers >= effectiveLimit)
                return (false, $"وصلت للحد الأقصى ({effectiveLimit} مستخدمين) في خطتك");

            return (true, null);
        }
        // هل يمكن إضافة طبيب جديد؟
        public async Task<(bool CanAdd, string? Error)> CanAddDoctor(Guid clinicId)
        {
            var subscription = await GetActiveSubscription(clinicId);

            if (subscription == null)
                return (false, "لا يوجد اشتراك نشط لهذه العيادة");

            if (subscription.EndDate < DateTime.UtcNow)
                return (false, "انتهت صلاحية الاشتراك");

            if (subscription.Plan.MaxDoctors == -1)
                return (true, null);

            var currentDoctors = await _db.Doctors
                .CountAsync(d => d.ClinicId == clinicId && !d.IsDeleted  && d.IsActive);

            if (currentDoctors >= subscription.Plan.MaxDoctors)
                return (false, $"وصلت للحد الأقصى ({subscription.Plan.MaxDoctors} أطباء) في خطتك");

            return (true, null);
        }
        // هل يمكن إضافة مريض جديد؟
        public async Task<(bool CanAdd, string? Error)> CanAddPatient(Guid clinicId)
        {
            var subscription = await GetActiveSubscription(clinicId);

            if (subscription == null)
                return (false, "لا يوجد اشتراك نشط لهذه العيادة");

            if (subscription.EndDate < DateTime.UtcNow)
                return (false, "انتهت صلاحية الاشتراك");

            if (subscription.Plan.MaxPatients == -1)
                return (true, null);

            // ✅ حد شهري متجدد — "مريض جديد بالشهر"، مو سقف تراكمي مدى الحياة.
            // بدون أي مهمة "تصفير" مجدولة — بما إنه الفلتر نفسه مبني على بداية
            // الشهر الحالي، العداد يرجع صفر تلقائياً أول كل شهر بدون أي تدخل
            var startOfMonth = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var newPatientsThisMonth = await _db.Patients
                .CountAsync(p => p.ClinicId == clinicId && !p.IsDeleted && p.CreatedAt >= startOfMonth);

            if (newPatientsThisMonth >= subscription.Plan.MaxPatients)
                return (false, $"وصلت للحد الأقصى ({subscription.Plan.MaxPatients} مريض جديد) لهذا الشهر في خطتك");

            return (true, null);
        }
    }

}
