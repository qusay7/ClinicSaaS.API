# تنصيب نسخة Cura المحلية (on-premise) على جهاز عيادة جديد

## 1. جهّز الحزمة (من جهاز التطوير)

```powershell
cd C:\Users\zozo\source\repos\ClinicSaaS.API
.\publish-onpremise.ps1
```

احفظ **كود `setupKey`** اللي يطبعه السكربت بالنهاية — تحتاجه بالخطوة 10.

## 2. انقل الحزمة للجهاز الجديد

انسخ مجلد `onprem-package` بالكامل (USB أو شبكة) إلى مسار على **قرص محلي حقيقي** بالجهاز
(⚠️ ليس قرص شبكة أو قرص مُعاد توجيهه عبر RDP — SQLite يحتاج قفل ملفات حقيقي لا تدعمه هذه الأقراص)،
مثلاً `C:\Cura`.

## 3. اضبط الإعدادات

افتح `appsettings.OnPremise.json` بجانب الـ exe، وعبّئ `JwtSettings:SecretKey` بمفتاح عشوائي
**مختلف لكل تثبيت** (لا تكرر نفس المفتاح بين عيادتين، ولا تستخدم مفتاح الإنتاج):

```powershell
$bytes = New-Object byte[] 48
[System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
$secretKey = [Convert]::ToBase64String($bytes)

$json = Get-Content C:\Cura\appsettings.OnPremise.json -Raw | ConvertFrom-Json
$json.JwtSettings.SecretKey = $secretKey
$json | ConvertTo-Json -Depth 5 | Set-Content C:\Cura\appsettings.OnPremise.json -Encoding utf8
```

اترك `ConnectionStrings:DefaultConnection` فاضياً — `clinic.db` (SQLite) يُنشأ تلقائياً بجانب الـ exe.

## 4. اضبط متغيّر البيئة (Machine-level)

```powershell
[System.Environment]::SetEnvironmentVariable('ASPNETCORE_ENVIRONMENT', 'OnPremise', 'Machine')
```

⚠️ **افتح نافذة PowerShell جديدة بعدها** — متغيّرات Machine-level لا تنعكس على الجلسة الحالية
المفتوحة مسبقاً.

## 5. ثبّت NSSM (لو غير موجود على الجهاز)

```powershell
Get-Command nssm -ErrorAction SilentlyContinue
```

لو ما طلعت نتيجة: حمّل من `nssm.cc/download`، فك الضغط، خذ `nssm.exe` من مجلد `win64`، انسخه
لمسار دائم بالـ PATH (مثلاً `C:\Tools`)، ثم:

```powershell
[System.Environment]::SetEnvironmentVariable('PATH', $env:PATH + ";C:\Tools", 'Machine')
```

(وافتح نافذة جديدة هنا كمان لتحديث PATH بالجلسة الحالية).

## 6. سجّل الخدمة

```powershell
nssm install ClinicSaaSOnPrem "C:\Cura\ClinicSaaS.API.exe"
nssm set ClinicSaaSOnPrem AppDirectory "C:\Cura"
nssm set ClinicSaaSOnPrem AppEnvironmentExtra "ASPNETCORE_ENVIRONMENT=OnPremise"
nssm start ClinicSaaSOnPrem
```

للتشخيص عند أي مشكلة (الخدمة لا تعمل)، أضف تسجيل المخرجات قبل `nssm start`:
```powershell
nssm set ClinicSaaSOnPrem AppStdout "C:\Cura\service-stdout.log"
nssm set ClinicSaaSOnPrem AppStderr "C:\Cura\service-stderr.log"
```

## 7. افتح المنفذ بجدار الحماية

```powershell
New-NetFirewallRule -DisplayName "Cura OnPrem" -Direction Inbound -Protocol TCP -LocalPort 5000 -Action Allow
```

(غيّر `5000` حسب المنفذ الفعلي — يظهر بأول سطر بملف `service-stdout.log` بعد التشغيل: "Now listening on: ...").

## 8. أصدر ترخيص جديد

من لوحة SuperAdmin على `cura100.com` → **"تراخيص النسخ المحلية"** → إصدار ترخيص جديد → احفظ الكود.

## 9. فعّل وأنشئ العيادة (من المتصفح، على الجهاز الجديد)

افتح `http://localhost:5000` (أو المنفذ الفعلي). التسلسل تلقائي بالكامل:

1. **شاشة التفعيل** — أدخل كود الترخيص من الخطوة 8.
2. **شاشة إعداد العيادة** (تظهر تلقائياً بعد التفعيل مباشرة) — عبّئ اسم العيادة واسمك، يعطيك
   اسم المستخدم وكلمة السر تلقائياً (احفظهم).
3. يدخلك مباشرة للوحة التحكم.

⚠️ هذه خطوة لمرة واحدة فقط — الباك إند يرفض إنشاء عيادة ثانية على نفس التثبيت.

## 10. (اختياري) حساب استعادة SuperAdmin محلي

لاستعادة الوصول لو نسي مدير العيادة كلمة سره لاحقاً:

```powershell
$body = @{ fullName = "..."; email = "..."; password = "..." } | ConvertTo-Json
Invoke-RestMethod -Uri "http://localhost:5000/api/auth/setup?setupKey=<من الخطوة 1>" `
  -Method Post -Body $body -ContentType "application/json; charset=utf-8"
```

ثم يُفضَّل حذف `Setup:SecretKey` من `appsettings.OnPremise.json`.

---

## تحديث تثبيت قائم لاحقاً

**لا تنسخ الحزمة الجديدة يدوياً فوق القديمة** — هذا يمحو `clinic.db` و`appsettings.OnPremise.json`
الحقيقيين بالخطأ (صار مرتين). استخدم دائماً:

```powershell
.\update-onpremise.ps1 -SourceDir "<مجلد onprem-package الجديد>" -TargetDir "C:\Cura" -ServiceName "ClinicSaaSOnPrem"
```

يحافظ تلقائياً على `clinic.db` و`appsettings.OnPremise.json` ولوجات NSSM.

## مشاكل شائعة

| العرض | السبب | الحل |
|---|---|---|
| الخدمة تفشل فوراً (SERVICE_STOPPED) بلا أي لوج | عادة working directory (AppDirectory) غير صحيح أو مجلد غير متاح لحساب LocalSystem | تأكد `AppDirectory` يشير بالضبط لمجلد الحزمة |
| `500` على أي طلب، حتى المسارات العامة | `JwtSettings:SecretKey` فاضي | عبّئه (خطوة 3) وأعد تشغيل الخدمة |
| الصفحة الرئيسية تعرض الموقع التسويقي بدل شاشة التفعيل | حزمة الفرونت إند بُنيت بـ `npm run build` العادي بدل `build:onprem` | تأكد `publish-onpremise.ps1` يستخدم `npm run build:onprem` (يفعل ذلك تلقائياً) |
| خطأ PowerShell غريب (Missing closing parenthesis) عند تشغيل السكربتات | ملف `.ps1` بدون UTF-8 BOM — Windows PowerShell 5.1 يقرأه بترميز خاطئ فيكسر النص العربي | تأكد الملف يبدأ بـ BOM (تحقق: أول 3 بايتات = `EF BB BF`) |
