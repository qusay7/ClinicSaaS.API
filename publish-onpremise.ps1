# ══════════════════════════════════════════════════════════════════════════
# يبني حزمة نسخة Cura on-premise جاهزة للتثبيت على جهاز عيادة واحد: الباك
# إند (self-contained، لا يحتاج .NET مثبّتاً على جهاز العميل) + الفرونت إند
# المبني بوضع on-premise، منسوخ داخل مجلد wwwroot-app الذي يستضيفه الباك
# إند نفسه (انظر Program.cs). لا يمس أي من مسارات نشر نسخة الويب
# (deploy.ps1 بكل مستودع) إطلاقاً.
# الاستخدام: من مجلد ClinicSaaS.API، شغّل: .\publish-onpremise.ps1
#   -FrontendRepo <مسار مستودع clinic-saas-client> (اختياري، له قيمة افتراضية)
# ══════════════════════════════════════════════════════════════════════════
param(
    [string]$FrontendRepo = "C:\Users\zozo\source\repos\clinic-saas-client",
    [string]$OutDir = "$PSScriptRoot\onprem-package"
)

$ErrorActionPreference = 'Stop'
function Step($msg) { Write-Host "`n== $msg ==" -ForegroundColor Cyan }

Step "تنظيف مجلد الحزمة السابق (لو وجد)"
Remove-Item $OutDir -Recurse -Force -ErrorAction SilentlyContinue

Step "بناء الباك إند (self-contained, win-x64)"
dotnet publish "$PSScriptRoot\ClinicSaaS.API.csproj" -c Release --self-contained -r win-x64 -o $OutDir
if ($LASTEXITCODE -ne 0) { Write-Host "فشل بناء الباك إند" -ForegroundColor Red; exit 1 }

# ✅ dotnet SDK ينسخ تلقائياً أي appsettings*.json بجذر المشروع لمجلد النشر،
# بغض النظر عن البيئة المستهدفة — هذا يُسرّب appsettings.Development.json
# (فيه connection string محلي + كلمة سر بريد SMTP حقيقية) لكل تثبيت عيادة.
# لا حاجة له إطلاقاً بنسخة on-premise (Deployment:Mode يُقرأ من appsettings.OnPremise.json فقط)
Remove-Item (Join-Path $OutDir "appsettings.Development.json") -Force -ErrorAction SilentlyContinue

Step "بناء الفرونت إند (وضع on-premise)"
if (-not (Test-Path $FrontendRepo)) {
    Write-Host "مستودع الفرونت إند غير موجود بالمسار: $FrontendRepo — مرّر -FrontendRepo بالمسار الصحيح" -ForegroundColor Red
    exit 1
}
Push-Location $FrontendRepo
npm run build:onprem
$buildExit = $LASTEXITCODE
Pop-Location
if ($buildExit -ne 0) { Write-Host "فشل بناء الفرونت إند" -ForegroundColor Red; exit 1 }

Step "نسخ ناتج الفرونت إند إلى wwwroot-app داخل حزمة الباك إند"
$appDir = Join-Path $OutDir "wwwroot-app"
New-Item -ItemType Directory -Path $appDir -Force | Out-Null
Copy-Item "$FrontendRepo\dist\*" $appDir -Recurse -Force

Step "نسخ قالب إعدادات on-premise"
# ✅ مفتاح Setup:SecretKey عشوائي لكل تثبيت — بدونه لا توجد أي طريقة لإنشاء
# أول حساب SuperAdmin محلي عبر POST /api/auth/setup، وهذا يعني عدم وجود أي
# مسار لاستعادة حساب ClinicAdmin إذا نسي صاحب العيادة كلمة السر ولا يوجد
# حساب ثانٍ بنفس العيادة. يُستخدم مرة واحدة فقط لإنشاء الـ SuperAdmin، ويفضَّل
# حذفه من appsettings.OnPremise.json بعد ذلك
$setupKeyBytes = New-Object byte[] 24
[System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($setupKeyBytes)
$setupKey = [Convert]::ToBase64String($setupKeyBytes) -replace '[+/=]', ''

$settingsTemplate = @{
    ConnectionStrings = @{ DefaultConnection = "" }
    Deployment        = @{ Mode = "OnPremise"; ActivationServerUrl = "https://cura100.com" }
    JwtSettings       = @{ SecretKey = ""; Issuer = "ClinicSaaS"; Audience = "ClinicSaaS"; ExpiryDays = 365 }
    Setup             = @{ SecretKey = $setupKey }
} | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText((Join-Path $OutDir "appsettings.OnPremise.json"), $settingsTemplate, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "`nالحزمة جاهزة بمجلد: $OutDir" -ForegroundColor Green
Write-Host "الخطوات المتبقية (يدوية، لمرة واحدة بجهاز العيادة):" -ForegroundColor Yellow
Write-Host "  1) انسخ مجلد الحزمة كاملاً لجهاز العيادة (مثلاً C:\Cura)"
Write-Host "  2) ضَع مفتاح JwtSettings:SecretKey حقيقي بـ appsettings.OnPremise.json (أو كمتغير بيئة)، واسمه ASPNETCORE_ENVIRONMENT=OnPremise ليقرأه التطبيق كتجاوز إضافي"
Write-Host "  3) سجّل كخدمة Windows بأداة NSSM (نفس أداة خدمتي الإنتاج الحاليتين)، أشّر على ClinicSaaS.API.exe"
Write-Host "  4) افتح منفذ الخدمة بجدار الحماية للسماح لأجهزة العيادة الأخرى بالدخول عبر الشبكة المحلية"
Write-Host "  5) بعد تشغيل الخدمة، أنشئ حساب SuperAdmin محلي واحد (للاستعادة عند نسيان كلمة السر فقط) عبر:" -ForegroundColor Yellow
Write-Host "     POST /api/auth/setup?setupKey=$setupKey" -ForegroundColor Yellow
Write-Host "     Body: { `"fullName`": `"...`", `"email`": `"...`", `"password`": `"...`" } — ثم يُفضَّل حذف Setup:SecretKey من appsettings.OnPremise.json"
