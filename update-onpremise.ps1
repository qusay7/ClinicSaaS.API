# ══════════════════════════════════════════════════════════════════════════
# يحدّث تثبيت on-premise موجود بالفعل بأحدث نسخة من الحزمة (onprem-package)
# دون المساس بالملفات الخاصة بهذا التثبيت بالذات: قاعدة بيانات العيادة
# (clinic.db وملفات WAL/SHM المرافقة لها) وإعداداته (appsettings.OnPremise.json)
# ولوجات NSSM (*.log). هذا يحل مشكلة تكررت أكثر من مرة: نسخ الحزمة الجديدة
# بالكامل فوق القديمة كان يمحو بيانات العيادة الحقيقية بالخطأ.
#
# الاستخدام: من مجلد ClinicSaaS.API، بعد تشغيل .\publish-onpremise.ps1:
#   .\update-onpremise.ps1 -TargetDir "H:\Cura\onprem-package" -ServiceName "ClinicSaaSOnPrem"
#
# -ServiceName اختياري — لو تركته فاضياً، السكربت ينسخ الملفات فقط بدون
# إيقاف/تشغيل أي خدمة (تتولى ذلك يدوياً بنفسك قبل/بعد التشغيل)
# ══════════════════════════════════════════════════════════════════════════
param(
    [string]$SourceDir = "$PSScriptRoot\onprem-package",
    [Parameter(Mandatory = $true)]
    [string]$TargetDir,
    [string]$ServiceName = ""
)

$ErrorActionPreference = 'Stop'
function Step($msg) { Write-Host "`n== $msg ==" -ForegroundColor Cyan }

if (-not (Test-Path $SourceDir)) {
    Write-Host "مجلد المصدر غير موجود: $SourceDir — شغّل .\publish-onpremise.ps1 أولاً" -ForegroundColor Red
    exit 1
}
if (-not (Test-Path $TargetDir)) {
    Write-Host "مجلد الهدف غير موجود: $TargetDir — هذا سكربت تحديث لتثبيت قائم، وليس تثبيتاً أول" -ForegroundColor Red
    exit 1
}

# ✅ ملفات خاصة بهذا التثبيت بالذات — تُستثنى من الاستبدال فقط لو كانت موجودة
# أصلاً بالهدف (على تثبيت جديد تماماً لا يوجد شيء لنحميه، فتُنسخ القوالب عادي)
$preservePatterns = @('appsettings.OnPremise.json', 'clinic.db', 'clinic.db-shm', 'clinic.db-wal', '*.log')

if ($ServiceName) {
    Step "إيقاف الخدمة ($ServiceName)"
    nssm stop $ServiceName
}

Step "نسخ الملفات (مع الحفاظ على قاعدة البيانات والإعدادات المحلية)"
$skipped = @()
$copied = 0
Get-ChildItem $SourceDir -Recurse -File | ForEach-Object {
    $relativePath = $_.FullName.Substring($SourceDir.Length).TrimStart('\')
    $destPath = Join-Path $TargetDir $relativePath

    $matchesPreserve = $false
    foreach ($pattern in $preservePatterns) {
        if ($relativePath -like $pattern -or (Split-Path $relativePath -Leaf) -like $pattern) {
            $matchesPreserve = $true
            break
        }
    }

    if ($matchesPreserve -and (Test-Path $destPath)) {
        $skipped += $relativePath
        return
    }

    $destDir = Split-Path $destPath -Parent
    if (-not (Test-Path $destDir)) { New-Item -ItemType Directory -Path $destDir -Force | Out-Null }
    Copy-Item $_.FullName $destPath -Force
    $copied++
}

Write-Host "نُسخ: $copied ملف" -ForegroundColor Green
if ($skipped.Count -gt 0) {
    Write-Host "`nاستُثني من الاستبدال (محفوظ كما هو):" -ForegroundColor Yellow
    $skipped | ForEach-Object { Write-Host "  - $_" -ForegroundColor Yellow }
}

if ($ServiceName) {
    Step "تشغيل الخدمة ($ServiceName)"
    nssm start $ServiceName
}

Write-Host "`nتم التحديث بنجاح." -ForegroundColor Green
