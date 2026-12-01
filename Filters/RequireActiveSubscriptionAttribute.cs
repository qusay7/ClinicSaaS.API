using ClinicSaaS.API.Data;
using ClinicSaaS.API.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace ClinicSaaS.API.Filters
{
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    public class RequireActiveSubscriptionAttribute : Attribute, IAsyncActionFilter
    {
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var clinicContext = context.HttpContext.RequestServices.GetRequiredService<IClinicContext>();

            if (clinicContext.Role == "SuperAdmin" || clinicContext.Role == "ClinicStaff")
            {
                await next();
                return;
            }

            // ✅ نسخة on-premise — لا يوجد صف Subscriptions حيّ يُجدَّد (صف
            // الاشتراك التجريبي الوحيد المُنشأ عند /public/signup ينتهي ولا
            // يُجدَّد أبداً لهذا الوضع). الفحص هنا كان ينسى هذا تماماً فيحظر كل
            // مستخدم حقيقي (ClinicAdmin/Doctor/Receptionist) بـ402 بعد انتهاء
            // تلك الفترة التجريبية، حتى مع ترخيص مفعَّل ومدفوع بالكامل عبر
            // ILicenseService. نفس مصدر الحقيقة المستخدَم بالفعل بـ
            // SubscriptionService.GetActiveSubscription، لكن هنا القرار
            // allow/block مباشر بدل "صف Subscription فاضي = سماح" المستخدَم هناك
            var config = context.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
            if (config["Deployment:Mode"] == "OnPremise")
            {
                var licenseService = context.HttpContext.RequestServices.GetRequiredService<ILicenseService>();
                if (!licenseService.IsActivated || !licenseService.IsActive)
                {
                    context.Result = new ObjectResult(new
                    {
                        code = "LICENSE_INACTIVE",
                        message = "هذا التثبيت غير مُفعَّل أو تم تعليق ترخيصه. تواصل مع الدعم.",
                    })
                    { StatusCode = StatusCodes.Status402PaymentRequired };
                    return;
                }

                await next();
                return;
            }

            var db = context.HttpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
            var subscription = await db.Subscriptions
                .AsNoTracking()
                .Where(s => s.ClinicId == clinicContext.ClinicId && s.IsActive)
                .OrderByDescending(s => s.EndDate)
                .FirstOrDefaultAsync();

            if (subscription == null || subscription.EndDate <= DateTime.UtcNow)
            {
                context.Result = new ObjectResult(new
                {
                    code = "SUBSCRIPTION_EXPIRED",
                    message = "انتهى اشتراك العيادة. يرجى التجديد للمتابعة.",
                    expiredAt = subscription?.EndDate
                })
                { StatusCode = StatusCodes.Status402PaymentRequired };
                return;
            }

            await next();
        }
    }
}