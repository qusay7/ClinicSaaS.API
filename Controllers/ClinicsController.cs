using ClinicSaaS.API.Data;
using ClinicSaaS.API.DTOs.Clinics;
using ClinicSaaS.API.DTOs.Patients;
using ClinicSaaS.API.Services;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ClinicSaaS.API.Controllers
{
    /*
      [Authorize]                    → أي مستخدم مسجّل
      [Authorize(Roles = "SuperAdmin")] → SuperAdmin فقط ✅
    */

    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class ClinicsController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        private readonly IClinicContext _clinicContext;
        private readonly IWebHostEnvironment _env;

        public ClinicsController(ApplicationDbContext db, IClinicContext clinicContext, IWebHostEnvironment env)
        {
            _db = db;
            _clinicContext = clinicContext;
            _env = env;
        }

        // GET: api/clinics
        // SuperAdmin فقط — جلب كل العيادات
        [HttpGet]
        [Authorize(Roles = "SuperAdmin")]
        public async Task<ActionResult<IEnumerable<ClinicResponseDto>>> GetAll()
        {
            var clinics = await _db.Clinics
                .OrderByDescending(c => c.CreatedAt)
                .ToListAsync();

            var result = clinics.Select(c => ToResponse(c)).ToList();
            return Ok(result);
        }

        // ✅ GET: api/clinics/letterhead — اسم/شعار/عنوان/هاتف العيادة بس، لأي
        // مستخدم مسجّل بالعيادة (طبيب، استقبال...) عشان ترويسة فورمات الطباعة
        // (الوصفة، التحاليل، الأشعة...) — بدون فتح GetById الكاملة (فيها بيانات
        // حساسة: مفتاح الفوترة الإلكترونية، بيانات المالك...) لكل الأدوار
        [HttpGet("letterhead")]
        public async Task<ActionResult> GetLetterhead()
        {
            if (_clinicContext.ClinicId == null) return Unauthorized();

            var clinic = await _db.Clinics
                .Where(c => c.Id == _clinicContext.ClinicId)
                .Select(c => new { c.Name, c.Logo, c.Address, c.Phone })
                .FirstOrDefaultAsync();

            if (clinic == null) return NotFound();
            return Ok(clinic);
        }

        // GET: api/clinics/{id}
        [HttpGet("{id}")]
        [Authorize(Roles = "SuperAdmin,ClinicStaff,ClinicAdmin")]
        public async Task<ActionResult<ClinicResponseDto>> GetById(Guid id)
        {
            // ClinicAdmin يرى عيادته فقط
            if (_clinicContext.Role == "ClinicAdmin" && id != _clinicContext.ClinicId)
                return Forbid();

            var clinic = await _db.Clinics.FirstOrDefaultAsync(c => c.Id == id);
            if (clinic == null)
                return NotFound();

            return Ok(ToResponse(clinic));
        }

        // GET: api/clinics/by-subdomain/{subdomain}
        [HttpGet("by-subdomain/{subdomain}")]
        [AllowAnonymous]
        public async Task<ActionResult> GetBySubdomain(string subdomain)
        {
            if (subdomain.ToLower() == "admin")
                return Ok(new { name = "Cura Admin", logo = (string?)null, isAdmin = true });

            var clinic = await _db.Clinics
                .FirstOrDefaultAsync(c => c.Subdomain == subdomain && c.IsActive);

            if (clinic == null)
                return NotFound(new { message = "العيادة غير موجودة أو غير نشطة" });

            return Ok(new
            {
                id = clinic.Id,
                name = clinic.Name,
                logo = clinic.Logo,
                isAdmin = false,
            });
        }

        // POST: api/clinics
        // SuperAdmin فقط — إنشاء عيادة جديدة
        [HttpPost]
        [Authorize(Roles = "SuperAdmin")]
        public async Task<ActionResult<ClinicResponseDto>> Create([FromBody] CreateClinicDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto.Name))
                return BadRequest("Clinic name is required.");

            var subdomainExists = await _db.Clinics
                .AnyAsync(c => c.Subdomain == dto.subDomain);
            if (subdomainExists)
                return BadRequest("Subdomain already exists.");

            var clinic = new Clinic
            {
                Id = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                IsActive = true,
                Name = dto.Name,
                Subdomain = dto.subDomain,
                Logo = dto.Logo,
                Address = dto.Address,
                Phone = dto.Phone,
                Website = dto.website,
                Email = dto.Email,
                OwnerName = dto.OwnerName,
                OwnerEmail = dto.OwnerEmail,
                OwnerPhone = dto.OwnerPhone,
                TaxNumber = dto.TaxNumber,
                SourceNumber = dto.CommercialRegister,
                InvoiceId = dto.InvoiceId,
                InvoiceKey = dto.InvoiceKey,
                Description = dto.Description,
                // ✅ يحدد توقيت العيادة الفعلي بدل الافتراضي الثابت دائماً
                TimeZone = string.IsNullOrWhiteSpace(dto.TimeZone) ? "Asia/Amman" : dto.TimeZone,
            };

            // ✅ العملة تُشتَق من البلد دائماً على السيرفر — لا نثق بعملة يرسلها العميل
            // بمعزل عن البلد، حتى لا يتعارضا (مثلاً بلد أردن مع عملة سعودية)
            if (!string.IsNullOrWhiteSpace(dto.Country) && CountryCurrencyMap.TryGetValue(dto.Country, out var newClinicCurrency))
            {
                clinic.Country = dto.Country;
                clinic.Currency = newClinicCurrency;
            }

            _db.Clinics.Add(clinic);

            // ✅ يمسك تعارض الـ Subdomain على مستوى قاعدة البيانات (حماية من التصادم اللحظي)
            try
            {
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                return BadRequest("Subdomain already exists.");
            }

            // ✅ إنشاء الأقسام الافتراضية تلقائياً
            var defaultDepartments = new[]
            {
                new { Name = "الاستقبال", NameEn = "Reception"      },
                new { Name = "الأسنان",   NameEn = "Dentistry"      },
                new { Name = "الأطفال",   NameEn = "Pediatrics"     },
                new { Name = "العيون",    NameEn = "Ophthalmology"  },
                new { Name = "المحاسبة",  NameEn = "Accounting"     },
                new { Name = "الإدارة",   NameEn = "Administration" },
                new { Name = "المختبر",   NameEn = "Laboratory"     },
                new { Name = "الأشعة",    NameEn = "Radiology"      },
                new { Name = "تمريض",     NameEn = "Nursing"        },
                new { Name = "صيدله",     NameEn = "Pharmacy"       },
            };

            // ✅ نلف إنشاء الأقسام بمعاملة — لو فشل جزء منها، نتراجع بالكامل
            using var transaction = await _db.Database.BeginTransactionAsync();
            try
            {
                foreach (var dept in defaultDepartments)
                {
                    _db.Departments.Add(new Department
                    {
                        Id = Guid.NewGuid(),
                        Name = dept.Name,
                        NameEn = dept.NameEn,
                        ClinicId = clinic.Id,
                        IsActive = true,
                        CreatedAt = DateTime.UtcNow,
                    });
                }

                await _db.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }

            return CreatedAtAction(nameof(GetById), new { id = clinic.Id }, ToResponse(clinic));
        }

        // PUT: api/clinics/{id}
        [HttpPut("{id}")]
        [Authorize(Roles = "SuperAdmin,ClinicAdmin")]
        public async Task<ActionResult<ClinicResponseDto>> Update(Guid id, [FromBody] UpdateClinicDto dto)
        {
            if (_clinicContext.Role == "ClinicAdmin" && id != _clinicContext.ClinicId)
                return Forbid();

            var clinic = await _db.Clinics.FindAsync(id);
            if (clinic == null)
                return NotFound();

            if (string.IsNullOrWhiteSpace(dto.Name))
                return BadRequest("Clinic name is required.");
            clinic.Name = dto.Name;
            clinic.Phone = dto.Phone;
            clinic.Address = dto.Address;
            clinic.Email = dto.Email;
            clinic.Website = dto.Website;
            clinic.Description = dto.Description;
            clinic.OwnerName = dto.OwnerName;
            clinic.OwnerPhone = dto.OwnerPhone;
            clinic.OwnerEmail = dto.OwnerEmail;
            clinic.TaxNumber = dto.TaxNumber;

            // ✅ يحدّث التوقيت فقط لو المستخدم أرسل قيمة فعلية (ما نمسحه لو الحقل فاضي)
            if (!string.IsNullOrWhiteSpace(dto.TimeZone))
                clinic.TimeZone = dto.TimeZone;
            if (!string.IsNullOrWhiteSpace(dto.TimeFormat))
                clinic.TimeFormat = dto.TimeFormat;

            clinic.NotifyOnCreate = dto.NotifyOnCreate;
            clinic.NotifyOnEdit = dto.NotifyOnEdit;
            clinic.NotifyOnCancel = dto.NotifyOnCancel;
            clinic.NotifyBefore12h = dto.NotifyBefore12h;
            clinic.NotifyBefore1h = dto.NotifyBefore1h;

            // ✅ العملة تُشتَق من البلد دائماً على السيرفر (لا نثق بعملة منفصلة من العميل)
            if (!string.IsNullOrWhiteSpace(dto.Country))
            {
                if (!CountryCurrencyMap.TryGetValue(dto.Country, out var updatedCurrency))
                    return BadRequest("Invalid country code.");
                clinic.Country = dto.Country;
                clinic.Currency = updatedCurrency;
            }

            await _db.SaveChangesAsync();
            return Ok(ToResponse(clinic));


        }

        // ✅ البلدان المدعومة وعملة كل بلد — العملة تُشتَق من البلد دائماً، لا تُختار بمعزل عنه
        private static readonly Dictionary<string, string> CountryCurrencyMap = new()
        {
            ["JO"] = "JOD", // الأردن — دينار أردني
            ["PS"] = "ILS", // فلسطين — شيكل
            ["SA"] = "SAR", // السعودية — ريال سعودي
            ["SY"] = "SYP", // سوريا — ليرة سورية
            ["LB"] = "LBP", // لبنان — ليرة لبنانية
            ["AE"] = "AED", // الإمارات — درهم إماراتي
        };

        // ✅ POST: api/clinics/{id}/logo
        // رفع/تحديث شعار العيادة — يُخزَّن بمجلد wwwroot عام (بدون توثيق للعرض) لأنه
        // يظهر بصفحة تسجيل الدخول قبل ما يكون فيه أي جلسة، وأيضاً يُستخدم بالطباعة
        [HttpPost("{id}/logo")]
        [Authorize(Roles = "SuperAdmin,ClinicAdmin")]
        [RequestSizeLimit(5_000_000)] // 5 ميجا كحد تقني للحماية
        public async Task<IActionResult> UploadLogo(Guid id, IFormFile file)
        {
            if (_clinicContext.Role == "ClinicAdmin" && id != _clinicContext.ClinicId)
                return Forbid();

            if (file == null || file.Length == 0)
                return BadRequest("No file provided");

            var clinic = await _db.Clinics.FindAsync(id);
            if (clinic == null)
                return NotFound();

            try
            {
                // ✅ حذف الصورة القديمة بشكل آمن
                if (!string.IsNullOrEmpty(clinic.Logo))
                {
                    var oldFilePath = Path.Combine("wwwroot", clinic.Logo.TrimStart('/'));
                    if (System.IO.File.Exists(oldFilePath))
                    {
                        try
                        {
                            System.IO.File.Delete(oldFilePath);
                        }
                        catch (Exception ex)
                        {
                            // لو فشل الحذف، ما نوقف العملية — نكمل برفع الجديد
                            Console.WriteLine($"Could not delete old logo: {ex.Message}");
                        }
                    }
                }

                // ✅ إنشاء الـ folder إذا ما موجود
                var logoDir = Path.Combine("wwwroot", "logos");
                if (!Directory.Exists(logoDir))
                    Directory.CreateDirectory(logoDir);

                // ✅ رفع الصورة الجديدة
                var fileName = $"{id}.png";
                var filePath = Path.Combine(logoDir, fileName);

                using (var stream = new FileStream(filePath, FileMode.Create))
                {
                    await file.CopyToAsync(stream);
                }

                // ✅ تحديث الـ DB
                clinic.Logo = $"/logos/{fileName}";
                clinic.UpdatedAt = DateTime.UtcNow;
                _db.Clinics.Update(clinic);
                await _db.SaveChangesAsync();

                return Ok(new { logo = clinic.Logo });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { error = ex.Message });
            }
        }

        // PATCH: api/clinics/{id}/toggle
        [HttpPatch("{id}/toggle")]
        [Authorize(Roles = "SuperAdmin")]
        public async Task<ActionResult> Toggle(Guid id)
        {
            var clinic = await _db.Clinics.FindAsync(id);
            if (clinic == null) return NotFound();

            clinic.IsActive = !clinic.IsActive;
            await _db.SaveChangesAsync();
            return Ok(new { clinic.IsActive });
        }

        // POST: api/clinics/{id}/reset-admin-password
        // ✅ SuperAdmin فقط — يولّد كلمة مرور عشوائية جديدة لحساب ClinicAdmin الخاص
        // بهذه العيادة ويعرضها لحظة التوليد فقط (لا يوجد تخزين قابل للاسترجاع
        // للقديمة — PasswordHash هاش باتجاه واحد دائماً)
        [HttpPost("{id}/reset-admin-password")]
        [Authorize(Roles = "SuperAdmin")]
        public async Task<ActionResult> ResetAdminPassword(Guid id)
        {
            var admin = await _db.Users.FirstOrDefaultAsync(u => u.ClinicId == id && u.Role == "ClinicAdmin" && !u.IsDeleted);
            if (admin == null)
                return NotFound("لا يوجد حساب مدير لهذه العيادة");

            var newPassword = PasswordGenerator.Generate();
            admin.PasswordHash = BCrypt.Net.BCrypt.HashPassword(newPassword);
            await _db.SaveChangesAsync();

            return Ok(new { username = admin.Username, email = admin.Email, password = newPassword });
        }

        // DELETE: api/clinics/{id}
        // ✅ SuperAdmin فقط — حذف نهائي للعيادة وكل بياناتها من كل الجداول المرتبطة
        // (مرضى، مواعيد، فواتير، مستخدمون، أدوار...) — لا يوجد تراجع، ولا نسخة احتياطية
        // تلقائية.
        //
        // ✅ ExecuteDeleteAsync (حذف مباشر بقاعدة البيانات، بدون تحميل الصفوف كـ tracked
        // entities للذاكرة) بدل الطريقة القديمة (ToListAsync + RemoveRange + SaveChanges
        // واحدة بالنهاية) — لعيادة قديمة فيها مئات آلاف الصفوف كانت الطريقة القديمة تحمّل
        // كل هذا للذاكرة دفعة واحدة قبل الحذف، بطيء جداً وخطر timeout حقيقي.
        //
        // ⚠️ الفرق الجوهري: ExecuteDeleteAsync تُنفَّذ فوراً بترتيب الاستدعاء، على عكس
        // الطريقة القديمة اللي كان فيها change tracker الخاص بـEF يعيد ترتيب جمل DELETE
        // تلقائياً حسب شجرة علاقات FK بالموديل بدل الالتزام بترتيب RemoveRange الحرفي.
        // الترتيب أدناه **مُستخرَج يدوياً من ApplicationDbContextModelSnapshot.cs ومرتّب
        // طوبولوجياً** (كل جدول يُحذف قبل أي جدول آخر بهذه القائمة يشير إليه بمفتاح خارجي)
        // — لا تُعدّل الترتيب بدون إعادة فحص شجرة FK الكاملة، وتم التحقق منه بحذف تجريبي
        // محلي كامل (كل الجداول الثلاثين) قبل الدمج.
        [HttpDelete("{id}")]
        [Authorize(Roles = "SuperAdmin")]
        public async Task<ActionResult> Delete(Guid id)
        {
            var clinic = await _db.Clinics.FindAsync(id);
            if (clinic == null) return NotFound();

            using var transaction = await _db.Database.BeginTransactionAsync();
            try
            {
                var doctorIds = await _db.Doctors.Where(x => x.ClinicId == id).Select(x => x.Id).ToListAsync();
                var userIds = await _db.Users.Where(x => x.ClinicId == id).Select(x => x.Id).ToListAsync();
                var departmentIds = await _db.Departments.Where(x => x.ClinicId == id).Select(x => x.Id).ToListAsync();
                var roleIds = await _db.Roles.Where(x => x.ClinicId == id).Select(x => x.Id).ToListAsync();
                var diagnosisTemplateIds = await _db.DiagnosisTemplates.Where(x => x.ClinicId == id).Select(x => x.Id).ToListAsync();
                var treatmentPlanIds = await _db.TreatmentPlans.Where(x => x.ClinicId == id).Select(x => x.Id).ToListAsync();
                var invoiceIds = await _db.Invoices.Where(x => x.ClinicId == id).Select(x => x.Id).ToListAsync();

                // الجولة 1 — جداول بلا أي جدول آخر بهذه القائمة يشير إليها (أوراق الشجرة)
                await _db.DiagnosisMedications.Where(x => diagnosisTemplateIds.Contains(x.DiagnosisTemplateId)).ExecuteDeleteAsync();
                await _db.DiagnosisTests.Where(x => diagnosisTemplateIds.Contains(x.DiagnosisTemplateId)).ExecuteDeleteAsync();
                await _db.DiagnosisProcedures.Where(x => diagnosisTemplateIds.Contains(x.DiagnosisTemplateId)).ExecuteDeleteAsync();
                await _db.TreatmentSessions.Where(x => treatmentPlanIds.Contains(x.TreatmentPlanId)).ExecuteDeleteAsync();
                await _db.InvoiceItems.Where(x => invoiceIds.Contains(x.InvoiceId)).ExecuteDeleteAsync();
                await _db.DoctorSchedules.Where(x => doctorIds.Contains(x.DoctorId)).ExecuteDeleteAsync();
                await _db.RefreshTokens.Where(x => x.UserId != null && userIds.Contains(x.UserId.Value)).ExecuteDeleteAsync();
                await _db.DepartmentRoles.Where(x => departmentIds.Contains(x.DepartmentId) || roleIds.Contains(x.RoleId)).ExecuteDeleteAsync();
                await _db.RolePermissions.Where(x => x.ClinicId == id || roleIds.Contains(x.RoleId)).ExecuteDeleteAsync();
                await _db.AppointmentVisitTypes.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.DoctorTemplateSettings.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.VisitNotes.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.VisitProcedureItems.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.LabOrders.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.NotificationLogs.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.Staff.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.Absences.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.Subscriptions.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.ClinicSchedules.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.ErrorLogs.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.AppNotifications.Where(x => x.ClinicId == id).ExecuteDeleteAsync();

                // الجولة 2 — تعتمد فقط على جداول الجولة 1
                await _db.Attachments.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.TreatmentPlans.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.Invoices.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.Procedures.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.DiagnosisTemplates.Where(x => x.ClinicId == id).ExecuteDeleteAsync();

                // الجولة 3 — Invoice.PaymentDetailId يجعل PaymentDetail يُحذف بعد Invoice
                await _db.PaymentDetails.Where(x => x.ClinicId == id).ExecuteDeleteAsync();

                // الجولة 4 — PaymentDetail/Attachment/LabOrder/VisitNote/VisitProcedureItem
                // كلها تشير لهذه الثلاثة، فيجب حذفها جميعاً قبل هذه الجولة (مُطبَّق أعلاه)
                await _db.Appointments.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.InsuranceClaims.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.QueueEntries.Where(x => x.ClinicId == id).ExecuteDeleteAsync();

                // الجولة 5
                await _db.Settlements.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.TreatmentPlanTemplates.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.PatientInsurances.Where(x => x.ClinicId == id).ExecuteDeleteAsync();

                // الجولة 6
                await _db.Doctors.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.InsuranceCompanies.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.Patients.Where(x => x.ClinicId == id).ExecuteDeleteAsync();

                // الجولة 7
                await _db.Users.Where(x => x.ClinicId == id).ExecuteDeleteAsync();

                // الجولة 8
                await _db.Departments.Where(x => x.ClinicId == id).ExecuteDeleteAsync();
                await _db.Roles.Where(x => x.ClinicId == id).ExecuteDeleteAsync();

                _db.Clinics.Remove(clinic);
                await _db.SaveChangesAsync();
                await transaction.CommitAsync();

                return Ok(new { message = "تم حذف العيادة وكل بياناتها نهائياً" });
            }
            catch (Exception)
            {
                await transaction.RollbackAsync();
                throw;
            }
        }

        // ═══════════════════════════════════════
        // GET: api/clinics/workload-report
        // تقرير حجم عمل كل عيادة للأدمن — عدد مرات تجديد الاشتراك ونوعه الحالي،
        // عدد المستخدمين، عدد المرضى، وعدد الحركات (مواعيد + طوارئ) بمدى تاريخ
        // اختياري — يفرز الفرونت إند حسب أي عمود لمقارنة حجم العيادات
        // ?from= &to=
        // ═══════════════════════════════════════
        [HttpGet("workload-report")]
        [Authorize(Roles = "SuperAdmin")]
        public async Task<ActionResult> GetWorkloadReport([FromQuery] string? from, [FromQuery] string? to)
        {
            DateTime? fromDate = null, toDateExclusive = null;
            if (!string.IsNullOrEmpty(from) && DateTime.TryParse(from, out var fd)) fromDate = fd.Date;
            if (!string.IsNullOrEmpty(to) && DateTime.TryParse(to, out var td)) toDateExclusive = td.Date.AddDays(1);

            var clinics = await _db.Clinics.OrderBy(c => c.Name).ToListAsync();
            var clinicIds = clinics.Select(c => c.Id).ToList();

            var renewalCounts = await _db.Subscriptions
                .Where(s => clinicIds.Contains(s.ClinicId))
                .GroupBy(s => s.ClinicId)
                .Select(g => new { ClinicId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.ClinicId, x => x.Count);

            var currentSubByClinic = (await _db.Subscriptions
                .Include(s => s.Plan)
                .Where(s => clinicIds.Contains(s.ClinicId) && s.IsActive)
                .ToListAsync())
                .GroupBy(s => s.ClinicId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.EndDate).First());

            var userCounts = await _db.Users
                .Where(u => u.ClinicId != null && clinicIds.Contains(u.ClinicId.Value) && !u.IsDeleted)
                .GroupBy(u => u.ClinicId!.Value)
                .Select(g => new { ClinicId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.ClinicId, x => x.Count);

            var patientCounts = await _db.Patients
                .Where(p => clinicIds.Contains(p.ClinicId) && !p.IsDeleted)
                .GroupBy(p => p.ClinicId)
                .Select(g => new { ClinicId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.ClinicId, x => x.Count);

            var apptQuery = _db.Appointments.Where(a => clinicIds.Contains(a.ClinicId) && !a.IsDeleted);
            if (fromDate.HasValue) apptQuery = apptQuery.Where(a => a.AppointmentDate >= fromDate.Value);
            if (toDateExclusive.HasValue) apptQuery = apptQuery.Where(a => a.AppointmentDate < toDateExclusive.Value);
            var apptCounts = await apptQuery
                .GroupBy(a => a.ClinicId)
                .Select(g => new { ClinicId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.ClinicId, x => x.Count);

            var queueQuery = _db.QueueEntries.Where(q => clinicIds.Contains(q.ClinicId) && !q.IsDeleted);
            if (fromDate.HasValue) queueQuery = queueQuery.Where(q => q.CreatedAt >= fromDate.Value);
            if (toDateExclusive.HasValue) queueQuery = queueQuery.Where(q => q.CreatedAt < toDateExclusive.Value);
            var queueCounts = await queueQuery
                .GroupBy(q => q.ClinicId)
                .Select(g => new { ClinicId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.ClinicId, x => x.Count);

            var result = clinics.Select(c =>
            {
                renewalCounts.TryGetValue(c.Id, out var renewals);
                currentSubByClinic.TryGetValue(c.Id, out var currentSub);
                userCounts.TryGetValue(c.Id, out var users);
                patientCounts.TryGetValue(c.Id, out var patients);
                apptCounts.TryGetValue(c.Id, out var appts);
                queueCounts.TryGetValue(c.Id, out var queues);
                return new
                {
                    clinicId = c.Id,
                    clinicName = c.Name,
                    isActive = c.IsActive,
                    renewalCount = renewals,
                    currentPlanName = currentSub?.Plan?.Name,
                    currentBillingCycle = currentSub?.BillingCycle,
                    subscriptionActive = currentSub != null,
                    subscriptionEndDate = currentSub?.EndDate,
                    usersCount = users,
                    patientsCount = patients,
                    appointmentsCount = appts,
                    emergencyVisitsCount = queues,
                    activityCount = appts + queues,
                };
            }).ToList();

            return Ok(result);
        }

        // دالة مساعدة
        private static ClinicResponseDto ToResponse(Clinic c) => new ClinicResponseDto
        {
            Id = c.Id,
            Name = c.Name,
            Subdomain = c.Subdomain,
            Logo = c.Logo,
            Address = c.Address,
            Phone = c.Phone,
            Website = c.Website,
            Email = c.Email,
            OwnerName = c.OwnerName,
            OwnerEmail = c.OwnerEmail,
            OwnerPhone = c.OwnerPhone,
            TaxNumber = c.TaxNumber,
            CommercialRegister = c.SourceNumber,
            InvoiceId = c.InvoiceId,
            InvoiceKey = c.InvoiceKey,
            Description = c.Description,
            IsActive = c.IsActive,
            CreatedAt = c.CreatedAt,
            TimeZone = c.TimeZone,   // ✅ جديد
            TimeFormat = c.TimeFormat,
            Country = c.Country,
            Currency = c.Currency,
            NotifyOnCreate = c.NotifyOnCreate,
            NotifyOnEdit = c.NotifyOnEdit,
            NotifyOnCancel = c.NotifyOnCancel,
            NotifyBefore12h = c.NotifyBefore12h,
            NotifyBefore1h = c.NotifyBefore1h,
        };
    }
}