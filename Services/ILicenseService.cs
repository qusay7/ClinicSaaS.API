namespace ClinicSaaS.API.Services
{
    // ✅ نسخة on-premise فقط — مصدر حدود الخطة (مستخدمين/أطباء/مرضى/رسائل)
    // محلياً، بدل صف Subscriptions الحيّ المستخدم بنسخة السحابة. يُسجَّل
    // بـ DI فقط عند Deployment:Mode=OnPremise (انظر Program.cs)
    public interface ILicenseService
    {
        bool IsActivated { get; }
        bool IsActive { get; }
        int MaxUsers { get; }
        int MaxDoctors { get; }
        int MaxPatients { get; }
        int MaxDailyMessages { get; }
        string? HardwareFingerprint { get; }

        // ✅ مفتاح تشفير بيانات العيادة محلياً (DEK) — يُولَّد محلياً تلقائياً
        // من أول تشغيل للتطبيق (بلا انتظار تفعيل)، ويبقى بالذاكرة فقط هنا.
        // يُستخدم بتشفير الأعمدة الحسّاسة (ApplicationDbContext.OnModelCreating)
        byte[]? DataKey { get; }

        // ✅ أول تفعيل (أو إعادة تفعيل) — يستدعي سيرفر التفعيل المركزي،
        // ويحفظ النتيجة محلياً مشفّرة بـ DPAPI عند النجاح
        Task<(bool Success, string? Error)> ActivateAsync(string licenseKey, string centralServerUrl);

        // ✅ نداء دوري اختياري (best-effort) — لا يرمي أي استثناء للمتصل،
        // يتجاهل الفشل بصمت (الإنترنت قد لا يكون متوفراً، وهذا متوقع ومقبول)
        Task SyncAsync();
    }
}
