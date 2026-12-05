using ClinicSaaS.API.Data;
using ClinicSaaS.API.DTOs.Users;
using ClinicSaaS.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ClinicSaaS.API.Filters;

namespace ClinicSaaS.API.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    [RequireActiveSubscription]
    public class UsersController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        private readonly IClinicContext _clinicContext;
        private readonly SubscriptionService _subscriptionService;
        private readonly IPdfExportService _pdfExport;
        private readonly IExcelExportService _excelExport;
        private readonly IWebHostEnvironment _env;

        public UsersController(ApplicationDbContext db, IClinicContext clinicContext, SubscriptionService subscriptionService,
            IPdfExportService pdfExport, IExcelExportService excelExport, IWebHostEnvironment env)
        {
            _db = db;
            _clinicContext = clinicContext;
            _subscriptionService = subscriptionService;
            _pdfExport = pdfExport;
            _excelExport = excelExport;
            _env = env;
        }

        // ✅ يحوّل رابط الشعار النسبي المخزّن (/logos/xxx.png?v=...) لمسار فعلي على القرص
        private string? ResolveLogoPath(string? logoUrl)
        {
            if (string.IsNullOrEmpty(logoUrl)) return null;
            var cleanPath = logoUrl.Split('?')[0].TrimStart('/');
            var fullPath = Path.Combine(_env.WebRootPath ?? Path.Combine(_env.ContentRootPath, "wwwroot"), cleanPath.Replace("logos/", "logos" + Path.DirectorySeparatorChar));
            return System.IO.File.Exists(fullPath) ? fullPath : null;
        }

        // GET: api/users
        [HttpGet]
        [Authorize(Roles = "SuperAdmin")]
        [RequireActiveSubscription]
        public async Task<ActionResult<IEnumerable<UserResponseDto>>> GetAll()
        {
            var users = await _db.Users
                .Include(u => u.Clinic)
                .OrderByDescending(u => u.CreatedAt)
                .ToListAsync();

            return Ok(users.Select(u => ToResponse(u)).ToList());
        }

        // GET: api/users/clinic/{clinicId}
        [HttpGet("clinic/{clinicId}")]
        [Authorize(Roles = "SuperAdmin,ClinicStaff,ClinicAdmin")]
        [RequireActiveSubscription]
        public async Task<ActionResult<IEnumerable<UserResponseDto>>> GetByClinic(Guid clinicId)
        {
            if (_clinicContext.Role == "ClinicAdmin" && clinicId != _clinicContext.ClinicId)
                return Forbid();

            var clinicExists = await _db.Clinics.AnyAsync(c => c.Id == clinicId);
            if (!clinicExists)
                return NotFound("Clinic not found.");

            var users = await _db.Users
                .Include(u => u.Clinic)
                .Where(u => u.ClinicId == clinicId)
                .OrderByDescending(u => u.CreatedAt)
                .ToListAsync();

            return Ok(users.Select(u => ToResponse(u)).ToList());
        }

        // POST: api/users
        [HttpPost]
        [Authorize(Roles = "SuperAdmin,ClinicStaff,ClinicAdmin")]
        [RequireActiveSubscription]
        public async Task<ActionResult<UserResponseDto>> Create([FromBody] CreateUserDto dto)
        {
            if (string.IsNullOrWhiteSpace(dto.FullName)) return BadRequest("Full name required");
            if (string.IsNullOrWhiteSpace(dto.Email)) return BadRequest("Email is required");
            if (string.IsNullOrWhiteSpace(dto.Password)) return BadRequest("Password required");

            var emailExists = await _db.Users.AnyAsync(u => u.Email == dto.Email);
            if (emailExists) return BadRequest("البريد الإلكتروني مستخدم مسبقاً");

            if (_clinicContext.Role == "SuperAdmin")
            {
                // ✅ أضفنا Nurse وAdministration employee — كانا موجودين أصلاً كأدوار
                // افتراضية (RoleSeedingService.ClinicRoles) لكن SuperAdmin ما كان
                // يقدر ينشئ مستخدم بهذا الدور مباشرة (ضروري لإنشاء حسابات تلقائية
                // عند إضافة عيادة جديدة بخطة فيها أكثر من مستخدم)
                var superAdminAllowedRoles = new[] { "ClinicAdmin", "ClinicStaff", "Doctor", "Receptionist", "Nurse", "Administration employee" };
                if (!superAdminAllowedRoles.Contains(dto.Role))
                    return BadRequest("دور غير صحيح");

                if (!dto.ClinicId.HasValue)
                    return BadRequest("العيادة مطلوبة");
            }
            else if (_clinicContext.Role == "ClinicAdmin")
            {
                dto.ClinicId = _clinicContext.ClinicId;

                // ✅ كان مقيّد بـ Doctor/Receptionist/ClinicStaff فقط — الآن أي دور
                // معرّف فعلياً لهذه العيادة (Nurse، Administration employee، ...) مسموح،
                // بشرط وجوده فعلاً (يحمي من قيمة Role غير صحيحة تدخل بالخطأ)
                var roleExists = await _db.Roles
                    .AnyAsync(r => r.ClinicId == dto.ClinicId && r.Name == dto.Role && r.IsActive);
                if (!roleExists)
                    return BadRequest("دور غير صحيح");
            }
            else if (_clinicContext.Role == "ClinicStaff")
            {
                if (dto.Role == "ClinicStaff") return Forbid();
                dto.ClinicId = _clinicContext.ClinicId;
            }

            if (dto.ClinicId.HasValue)
            {
                var (canAdd, error) = await _subscriptionService.CanAddUser(dto.ClinicId.Value);
                if (!canAdd) return BadRequest(error);
            }

            var clinic = await _db.Clinics
                .FirstOrDefaultAsync(c => c.Id == dto.ClinicId && c.IsActive);
            if (clinic == null)
                return BadRequest("العيادة غير موجودة أو غير مفعّلة");

            if (!string.IsNullOrWhiteSpace(dto.Username))
            {
                var usernameExists = await _db.Users.AnyAsync(u => u.Username == dto.Username.Trim());
                if (usernameExists) return BadRequest("اسم المستخدم مستخدم مسبقاً");
            }

            // ✅ منع تكرار اسم المستخدم بنفس العيادة
            var nameExists = await _db.Users.AnyAsync(u => u.ClinicId == dto.ClinicId && u.FullName == dto.FullName);
            if (nameExists)
                return BadRequest("يوجد مستخدم بنفس الاسم مسبقاً");

            var user = new User
            {
                Id = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow,
                IsActive = true,
                FullName = dto.FullName,
                Username = dto.Username?.Trim(),
                Email = dto.Email,
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password),
                Role = dto.Role,
                ClinicId = dto.ClinicId,
                DepartmentId = dto.DepartmentId,
            };

            // ✅ نلف كل العمليات المترابطة (User + ربط Staff + RoleId) بمعاملة واحدة
            // عشان لو صار خطأ بمنتصف الطريق، ما يبقى مستخدم "ناقص" بقاعدة البيانات
            using var transaction = await _db.Database.BeginTransactionAsync();
            try
            {
                _db.Users.Add(user);
                await _db.SaveChangesAsync();

                // ✅ ربط المستخدم ببطاقة موظف موجودة (بدل إنشاء Doctor تلقائياً كما كان سابقاً)
                // الآن بطاقة Staff هي مصدر الحقيقة — أي حساب دخول لازم يرتبط بموظف موجود مسبقاً،
                // وإذا كان ذلك الموظف طبيباً، فهو أصلاً مرتبط ببطاقة Doctor من خلال Staff.DoctorId.
                if (dto.StaffId.HasValue)
                {
                    var staff = await _db.Staff
                        .FirstOrDefaultAsync(s => s.Id == dto.StaffId.Value && s.ClinicId == dto.ClinicId);

                    if (staff == null)
                    {
                        await transaction.RollbackAsync();
                        return BadRequest("بطاقة الموظف المحددة غير موجودة أو لا تتبع لهذه العيادة");
                    }

                    if (staff.UserId.HasValue && staff.UserId != user.Id)
                    {
                        await transaction.RollbackAsync();
                        return BadRequest("هذا الموظف مرتبط بالفعل بحساب دخول آخر — قم بفك الربط أولاً");
                    }

                    staff.UserId = user.Id;
                    await _db.SaveChangesAsync();
                }

                // ✅ ربط الدور لجميع الأدوار
                var role = await _db.Roles
                    .FirstOrDefaultAsync(r => r.Name == dto.Role
                        && r.ClinicId == dto.ClinicId);

                if (role != null)
                {
                    user.RoleId = role.Id;
                    await _db.SaveChangesAsync();
                }

                await transaction.CommitAsync();
            }
            catch (DbUpdateException)
            {
                await transaction.RollbackAsync();
                return BadRequest("البريد الإلكتروني أو اسم المستخدم مستخدم بالفعل");
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }

            await _db.Entry(user).Reference(u => u.Clinic).LoadAsync();
            return CreatedAtAction(nameof(GetAll), new { id = user.Id }, ToResponse(user));
        }

        // ✅ GET: api/users/export?format=pdf|excel&clinicId=
        [HttpGet("export")]
        [Authorize(Roles = "SuperAdmin,ClinicStaff,ClinicAdmin")]
        [RequireActiveSubscription] 
        public async Task<ActionResult> Export([FromQuery] Guid? clinicId, [FromQuery] string format = "pdf", [FromQuery] string lang = "ar")
        {
            var isRtl = lang == "ar";

            // ✅ نفس منطق فلترة GetByClinic — ClinicAdmin يصدّر عيادته بس
            var targetClinicId = clinicId ?? _clinicContext.ClinicId;
            if (_clinicContext.Role == "ClinicAdmin" && targetClinicId != _clinicContext.ClinicId)
                return Forbid();

            var query = _db.Users.Include(u => u.Clinic).AsQueryable();
            if (targetClinicId.HasValue)
                query = query.Where(u => u.ClinicId == targetClinicId);

            var users = await query.OrderByDescending(u => u.CreatedAt).ToListAsync();
            var clinic = targetClinicId.HasValue ? await _db.Clinics.FindAsync(targetClinicId.Value) : null;

            var rows = users.Select(u => new List<string> {
                u.FullName, u.Email, u.Role,
                u.IsActive ? (isRtl ? "مفعّل" : "Active") : (isRtl ? "معطّل" : "Inactive"),
                u.CreatedAt.ToString("yyyy-MM-dd"),
            }).ToList();

            var columns = isRtl
                ? new List<string> { "الاسم", "البريد الإلكتروني", "الدور", "الحالة", "تاريخ الإنشاء" }
                : new List<string> { "Name", "Email", "Role", "Status", "Created" };

            var summary = new List<(string, string)> {
                (isRtl ? "إجمالي المستخدمين" : "Total Users", users.Count.ToString()),
                (isRtl ? "المفعّلين" : "Active", users.Count(u => u.IsActive).ToString()),
            };

            if (format == "excel")
            {
                var bytes = _excelExport.GenerateTableReport(new ExcelReportRequest
                {
                    SheetName = isRtl ? "المستخدمون" : "Users",
                    Title = isRtl ? "قائمة المستخدمين" : "Users List",
                    Columns = columns,
                    Rows = rows,
                    SummaryLines = summary,
                    IsRtl = isRtl,
                });
                return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "users.xlsx");
            }
            else
            {
                var bytes = _pdfExport.GenerateTableReport(new PdfReportRequest
                {
                    Title = isRtl ? "قائمة المستخدمين" : "Users List",
                    ClinicName = clinic?.Name ?? "",
                    LogoPath = ResolveLogoPath(clinic?.Logo),
                    IsRtl = isRtl,
                    Columns = columns,
                    Rows = rows,
                    SummaryLines = summary,
                });
                return File(bytes, "application/pdf", "users.pdf");
            }
        }

        // PATCH: api/users/{id}/toggle
        [HttpPatch("{id}/toggle")]
        [Authorize(Roles = "SuperAdmin,ClinicStaff,ClinicAdmin")]
        [RequireActiveSubscription]
        public async Task<ActionResult> Toggle(Guid id)
        {
            var user = await _db.Users.FindAsync(id);
            if (user == null)
                return NotFound();

            if (!_clinicContext.IsCompanyStaff && user.ClinicId != _clinicContext.ClinicId)
                return Forbid();

            // ✅ كانت تسمح بتجاوز حد المستخدمين بالخطة بالتعطيل والتفعيل بالتكرار
            // (عطّل مستخدم، أضف غيره، رجّع فعّل الأول) — الفحص هون بس عند إعادة
            // التفعيل (false → true)، مش عند التعطيل نفسه
            if (!user.IsActive && user.ClinicId.HasValue)
            {
                var (canAdd, error) = await _subscriptionService.CanAddUser(user.ClinicId.Value);
                if (!canAdd) return BadRequest(error);
            }

            user.IsActive = !user.IsActive;
            await _db.SaveChangesAsync();

            return Ok(new
            {
                message = user.IsActive ? "تم تفعيل المستخدم" : "تم تعطيل المستخدم",
                isActive = user.IsActive
            });
        }

        // PATCH: api/users/profile
        [HttpPatch("profile")]
        public async Task<ActionResult> UpdateProfile([FromBody] UpdateProfileDto dto)
        {
            var userId = _clinicContext.UserId;
            var user = await _db.Users.FindAsync(userId);

            if (user == null)
                return NotFound();

            if (!string.IsNullOrWhiteSpace(dto.FullName))
            {
                user.FullName = dto.FullName;

                var linkedDoctor = await _db.Doctors.FirstOrDefaultAsync(d => d.UserId == user.Id && !d.IsDeleted);
                if (linkedDoctor != null)
                    linkedDoctor.FullName = dto.FullName;

                // ✅ نفس احتياط الربط عبر DoctorId المستخدم بـ Update أدناه — بعض
                // سجلات Staff القديمة ما لها UserId مربوط مباشرة
                var linkedStaff = await _db.Staff.FirstOrDefaultAsync(s => !s.IsDeleted &&
                    (s.UserId == user.Id || (linkedDoctor != null && s.DoctorId == linkedDoctor.Id)));
                if (linkedStaff != null)
                    linkedStaff.FullName = dto.FullName;
            }

            if (!string.IsNullOrWhiteSpace(dto.NewPassword))
            {
                if (string.IsNullOrWhiteSpace(dto.CurrentPassword))
                    return BadRequest("كلمة المرور الحالية مطلوبة");

                if (!BCrypt.Net.BCrypt.Verify(dto.CurrentPassword, user.PasswordHash))
                    return BadRequest("كلمة المرور الحالية غير صحيحة");

                if (dto.NewPassword.Length < 6)
                    return BadRequest("كلمة المرور الجديدة يجب أن تكون 6 أحرف على الأقل");

                user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.NewPassword);
            }

            await _db.SaveChangesAsync();
            return Ok(new { message = "تم تحديث البيانات بنجاح" });
        }

        // GET: api/users/{id}
        [HttpGet("{id}")]
        [Authorize(Roles = "SuperAdmin,ClinicStaff,ClinicAdmin")]
        [RequireActiveSubscription]
        public async Task<ActionResult<UserResponseDto>> GetById(Guid id)
        {
            var user = await _db.Users.Include(u => u.Clinic).FirstOrDefaultAsync(u => u.Id == id);
            if (user == null) return NotFound();

            if (!_clinicContext.IsCompanyStaff && user.ClinicId != _clinicContext.ClinicId)
                return Forbid();

            return Ok(ToResponse(user));
        }

        // PUT: api/users/{id}
        [HttpPut("{id}")]
        [Authorize(Roles = "SuperAdmin,ClinicStaff,ClinicAdmin")]
        [RequireActiveSubscription]
        public async Task<ActionResult> Update(Guid id, [FromBody] UpdateUserDto dto)
        {
            var user = await _db.Users.FindAsync(id);
            if (user == null) return NotFound();

            if (!_clinicContext.IsCompanyStaff && user.ClinicId != _clinicContext.ClinicId)
                return Forbid();

            // ✅ ما حدا يقدر يحوّل مستخدم عادي لـ SuperAdmin أو يعدّل حساب SuperAdmin من هون
            if (user.Role == "SuperAdmin" || dto.Role == "SuperAdmin")
                return Forbid();

            if (string.IsNullOrWhiteSpace(dto.FullName)) return BadRequest("Full name required");
            if (string.IsNullOrWhiteSpace(dto.Role)) return BadRequest("Role required");

            if (_clinicContext.Role == "ClinicAdmin")
            {
                var roleExists = await _db.Roles
                    .AnyAsync(r => r.ClinicId == user.ClinicId && r.Name == dto.Role && r.IsActive);
                if (!roleExists)
                    return BadRequest("دور غير صحيح");
            }
            else if (_clinicContext.Role == "ClinicStaff")
            {
                if (dto.Role == "ClinicStaff") return Forbid();
            }
            else
            {
                var superAdminAllowedRoles = new[] { "ClinicAdmin", "ClinicStaff", "Doctor", "Receptionist" };
                if (!superAdminAllowedRoles.Contains(dto.Role))
                    return BadRequest("دور غير صحيح");
            }

            if (!string.IsNullOrWhiteSpace(dto.Username))
            {
                var username = dto.Username.Trim();
                var usernameExists = await _db.Users.AnyAsync(u => u.Id != id && u.Username == username);
                if (usernameExists) return BadRequest("اسم المستخدم مستخدم مسبقاً");

                user.Username = username;
                user.Email = $"{username}@CURA.COM";
            }

            var nameExists = await _db.Users.AnyAsync(u => u.Id != id && u.ClinicId == user.ClinicId && u.FullName == dto.FullName);
            if (nameExists) return BadRequest("يوجد مستخدم بنفس الاسم مسبقاً");

            if (!string.IsNullOrWhiteSpace(dto.Password))
            {
                if (dto.Password.Length < 6)
                    return BadRequest("كلمة المرور يجب أن تكون 6 أحرف على الأقل");
                user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password);
            }

            user.FullName = dto.FullName;
            user.Role = dto.Role;
            user.DepartmentId = dto.DepartmentId;

            var role = await _db.Roles.FirstOrDefaultAsync(r => r.Name == dto.Role && r.ClinicId == user.ClinicId);
            user.RoleId = role?.Id;

            // ✅ بطاقتا الطبيب والموظف (Doctors / Staff) لهما اسمهما الخاص المستقل عن
            // اسم المستخدم (User.FullName) — لو هذا الحساب مربوط بأي منهما، نزامن
            // الاسم فيهما أيضاً بدل ما يبقى الاسم القديم ظاهر بالمواعيد والجدولة
            // وبطاقة الموظف
            var linkedDoctor = await _db.Doctors.FirstOrDefaultAsync(d => d.UserId == user.Id && !d.IsDeleted);
            if (linkedDoctor != null)
                linkedDoctor.FullName = dto.FullName;

            // ✅ بعض سجلات Staff القديمة ما لها UserId مربوط مباشرة (رُبطت فقط عبر
            // DoctorId بالطبيب)، فنتحقق من الربط عبر الطبيب كمان، مو بس عبر
            // Staff.UserId مباشرة — غير هيك تضل بطاقة الموظف بلا تحديث بهالحالات
            var linkedStaff = await _db.Staff.FirstOrDefaultAsync(s => !s.IsDeleted &&
                (s.UserId == user.Id || (linkedDoctor != null && s.DoctorId == linkedDoctor.Id)));
            if (linkedStaff != null)
                linkedStaff.FullName = dto.FullName;

            await _db.SaveChangesAsync();
            return Ok(new { message = "تم تحديث المستخدم بنجاح" });
        }

        private static UserResponseDto ToResponse(User u) => new UserResponseDto
        {
            Id = u.Id,
            FullName = u.FullName,
            Username = u.Username,
            Email = u.Email,
            Role = u.Role,
            IsActive = u.IsActive,
            ClinicId = u.ClinicId,
            ClinicName = u.Clinic?.Name,
            DepartmentId = u.DepartmentId,
            CreatedAt = u.CreatedAt
        };
    }
}