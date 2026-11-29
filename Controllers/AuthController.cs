using ClinicSaaS.API.Data;
using ClinicSaaS.API.DTOs.Auth;
using ClinicSaaS.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace ClinicSaaS.API.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class AuthController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        private readonly JwtService _jwtService;
        private readonly IConfiguration _config;
        private readonly IRoleSeedingService _roleSeedingService;

        public AuthController(ApplicationDbContext db, JwtService jwtService, IConfiguration config, IRoleSeedingService roleSeedingService)
        {
            _db = db;
            _jwtService = jwtService;
            _config = config;
            _roleSeedingService = roleSeedingService;
        }

        // ✅ هل هذا المستخدم طبيب مرتبط بقسم من نوع "طوارئ"؟ — نفس منطق إيجاد
        // "الطبيب الحالي" من UserId المستخدم بأماكن أخرى (مثل AppointmentsController)
        private async Task<bool> IsEmergencyDoctorAsync(User user)
        {
            if (user.Role != "Doctor" || user.ClinicId == null) return false;
            var doctor = await _db.Doctors.FirstOrDefaultAsync(d =>
                d.UserId == user.Id && d.ClinicId == user.ClinicId && !d.IsDeleted);
            if (doctor?.DepartmentId == null) return false;
            var dept = await _db.Departments.FirstOrDefaultAsync(dp => dp.Id == doctor.DepartmentId);
            return dept?.Type == DepartmentType.Emergency;
        }

        // ─── Helper ───────────────────────────────────────────────────────────
        private static string Msg(string lang, string ar, string en)
            => lang == "ar" ? ar : en;

        // ✅ حماية brute-force: بعد 5 محاولات فاشلة متتالية يُقفل الحساب 15 دقيقة
        private const int MaxFailedLoginAttempts = 5;
        private const int LockoutMinutes = 15;

        // ✅ Helper لجلب الصلاحيات
        private async Task<List<string>> GetUserPermissionsAsync(User user)
        {
            if (user.Role == "SuperAdmin")
            {
                return await _db.Permissions
                    .Where(p => p.IsActive)
                    .Select(p => p.Name)
                    .ToListAsync();
            }

            // ✅ بدون التحقق من IsActive لأن RolePermission ما فيها هذا العمود
            return await _db.RolePermissions
                .Where(rp => rp.RoleId == user.RoleId)
                .Include(rp => rp.Permission)
                .Select(rp => rp.Permission.Name)
                .ToListAsync();
        }
        [HttpPost("setup")]
        public async Task<ActionResult> Setup([FromQuery] string setupKey, [FromBody] SetupSuperAdminDto dto)
        {
            var expectedKey = _config["Setup:SecretKey"];
            if (string.IsNullOrEmpty(expectedKey) || setupKey != expectedKey)
                return Unauthorized("مفتاح الإعداد غير صحيح");

            var exists = await _db.Users.AnyAsync(u => u.Role == "SuperAdmin");
            if (exists) return BadRequest("Super Admin already exists.");

            if (string.IsNullOrWhiteSpace(dto.Password) || dto.Password.Length < 8)
                return BadRequest("كلمة المرور يجب أن تكون 8 أحرف على الأقل");

            var superAdmin = new User
            {
                Id = Guid.NewGuid(),
                FullName = dto.FullName ?? "Super Admin",
                Email = dto.Email ?? "admin@clinicsaas.com",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password),
                Role = "SuperAdmin",
                IsActive = true,
                CreatedAt = DateTime.UtcNow,
            };
            _db.Users.Add(superAdmin);
            await _db.SaveChangesAsync();
            return Ok("Super Admin created successfully.");
        }

        // POST: api/auth/login
        [HttpPost("login")]
        public async Task<ActionResult<AuthResponseDto>> Login(
            [FromBody] LoginDto dto,
            [FromQuery] string lang = "ar",
            [FromQuery] string? subdomain = null)
        {
            if (string.IsNullOrWhiteSpace(dto.EmailOrUsername))
                return BadRequest(Msg(lang,
                    "البريد الإلكتروني أو اسم المستخدم مطلوب",
                    "Email or username is required"));

            var input = dto.EmailOrUsername.Trim().ToLower();

            var user = await _db.Users
                .Include(u => u.Clinic)
                .FirstOrDefaultAsync(u =>
                    u.IsActive &&
                    (u.Email.ToLower() == input ||
                     (u.Username != null && u.Username.ToLower() == input)));

            if (user == null)
                return Unauthorized(Msg(lang,
                    "البريد أو كلمة المرور غير صحيحة",
                    "Invalid email or password"));

            if (user.LockoutUntil.HasValue && user.LockoutUntil.Value > DateTime.UtcNow)
            {
                var minutesLeft = Math.Ceiling((user.LockoutUntil.Value - DateTime.UtcNow).TotalMinutes);
                return Unauthorized(Msg(lang,
                    $"الحساب مقفل مؤقتاً بسبب محاولات دخول فاشلة متكررة. حاول بعد {minutesLeft} دقيقة",
                    $"Account temporarily locked due to repeated failed login attempts. Try again in {minutesLeft} minute(s)"));
            }

            if (!BCrypt.Net.BCrypt.Verify(dto.Password, user.PasswordHash))
            {
                user.FailedLoginAttempts++;
                if (user.FailedLoginAttempts >= MaxFailedLoginAttempts)
                {
                    user.LockoutUntil = DateTime.UtcNow.AddMinutes(LockoutMinutes);
                    user.FailedLoginAttempts = 0;
                    await _db.SaveChangesAsync();
                    return Unauthorized(Msg(lang,
                        $"الحساب مقفل مؤقتاً بسبب محاولات دخول فاشلة متكررة. حاول بعد {LockoutMinutes} دقيقة",
                        $"Account temporarily locked due to repeated failed login attempts. Try again in {LockoutMinutes} minute(s)"));
                }
                await _db.SaveChangesAsync();
                return Unauthorized(Msg(lang,
                    "البريد أو كلمة المرور غير صحيحة",
                    "Invalid email or password"));
            }

            // ✅ دخول ناجح — نصفّر عداد المحاولات الفاشلة والقفل
            if (user.FailedLoginAttempts != 0 || user.LockoutUntil != null)
            {
                user.FailedLoginAttempts = 0;
                user.LockoutUntil = null;
            }

            // ✅ التحقق من انتماء المستخدم للعيادة المختارة
            if (!string.IsNullOrEmpty(subdomain) && subdomain.ToLower() != "admin")
            {
                // SuperAdmin يدخل بأي عيادة بدون قيود
                if (user.Role != "SuperAdmin")
                {
                    var clinic = await _db.Clinics
                        .FirstOrDefaultAsync(c => c.Subdomain == subdomain && c.IsActive);

                    if (clinic == null)
                        return BadRequest(Msg(lang,
                            "العيادة غير موجودة أو غير نشطة",
                            "Clinic not found or inactive"));

                    if (user.ClinicId != clinic.Id)
                        return Unauthorized(Msg(lang,
                            "ليس لديك صلاحية الدخول إلى هذه العيادة",
                            "You are not authorized to access this clinic"));
                }
            }

            // ✅ ربط RoleId تلقائياً إذا كان فارغاً
            if (user.RoleId == null)
            {
                var role = await _db.Roles
                    .FirstOrDefaultAsync(r => r.Name == user.Role);
                if (role != null)
                {
                    user.RoleId = role.Id;
                    await _db.SaveChangesAsync();
                }
            }

            var token = _jwtService.GenerateToken(user);

            var refreshTokenValue = _jwtService.GenerateRefreshToken();
            var refreshToken = new RefreshToken
            {
                Id = Guid.NewGuid(),
                Token = refreshTokenValue,
                UserId = user.Id,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(30),
                IsRevoked = false,
                UserAgent = Request.Headers.UserAgent.ToString(),
                IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
            };
            _db.RefreshTokens.Add(refreshToken);
            await _db.SaveChangesAsync();

            // ✅ جلب الصلاحيات
            var permissions = await GetUserPermissionsAsync(user);

            return Ok(new AuthResponseDto
            {
                Token = token,
                RefreshToken = refreshTokenValue,
                FullName = user.FullName,
                Email = user.Email,
                Role = user.Role,
                ClinicId = user.ClinicId,
                ClinicName = user.Clinic?.Name,
                TimeFormat = user.Clinic?.TimeFormat,
                Country = user.Clinic?.Country,
                Currency = user.Clinic?.Currency,
                Permissions = permissions, // ✅ جديد
                ExpiresAt = DateTime.UtcNow.AddDays(7),
                RefreshTokenExpiresAt = refreshToken.ExpiresAt,
                IsEmergencyDoctor = await IsEmergencyDoctorAsync(user),
            });
        }

        // POST: api/auth/refresh
        [HttpPost("refresh")]
        public async Task<ActionResult<AuthResponseDto>> Refresh([FromBody] RefreshTokenDto dto)
        {
            var refreshToken = await _db.RefreshTokens
                .Include(rt => rt.User).ThenInclude(u => u.Clinic)
                .FirstOrDefaultAsync(rt => rt.Token == dto.RefreshToken);

            if (refreshToken == null) return Unauthorized("Refresh Token غير صحيح");
            if (refreshToken.IsRevoked) return Unauthorized("Refresh Token تم إلغاؤه");
            if (refreshToken.ExpiresAt < DateTime.UtcNow) return Unauthorized("Refresh Token انتهت صلاحيته");
            if (!refreshToken.User.IsActive) return Unauthorized("الحساب غير نشط");

            refreshToken.IsRevoked = true;

            var newToken = _jwtService.GenerateToken(refreshToken.User);
            var newRefreshTokenValue = _jwtService.GenerateRefreshToken();
            var newRefreshToken = new RefreshToken
            {
                Id = Guid.NewGuid(),
                Token = newRefreshTokenValue,
                UserId = refreshToken.UserId,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(30),
                IsRevoked = false,
                UserAgent = Request.Headers.UserAgent.ToString(),
                IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
            };
            _db.RefreshTokens.Add(newRefreshToken);
            await _db.SaveChangesAsync();

            // ✅ جلب الصلاحيات
            var permissions = await GetUserPermissionsAsync(refreshToken.User);

            return Ok(new AuthResponseDto
            {
                Token = newToken,
                RefreshToken = newRefreshTokenValue,
                FullName = refreshToken.User.FullName,
                Email = refreshToken.User.Email,
                Role = refreshToken.User.Role,
                ClinicId = refreshToken.User.ClinicId,
                ClinicName = refreshToken.User.Clinic?.Name,
                TimeFormat = refreshToken.User.Clinic?.TimeFormat,
                Country = refreshToken.User.Clinic?.Country,
                Currency = refreshToken.User.Clinic?.Currency,
                Permissions = permissions, // ✅ جديد
                ExpiresAt = DateTime.UtcNow.AddDays(7),
                RefreshTokenExpiresAt = newRefreshToken.ExpiresAt,
                IsEmergencyDoctor = await IsEmergencyDoctorAsync(refreshToken.User),
            });
        }

        // POST: api/auth/logout
        [HttpPost("logout")]
        public async Task<ActionResult> Logout([FromBody] RefreshTokenDto dto)
        {
            var refreshToken = await _db.RefreshTokens
                .FirstOrDefaultAsync(rt => rt.Token == dto.RefreshToken);

            if (refreshToken == null) return NotFound("Refresh Token غير موجود");

            refreshToken.IsRevoked = true;
            await _db.SaveChangesAsync();
            return Ok(new { message = "تم تسجيل الخروج بنجاح" });
        }

        // GET: api/auth/sessions — أجهزة/متصفحات المستخدم الحالي المسجّلة دخول فعلياً
        [HttpGet("sessions")]
        [Authorize]
        public async Task<ActionResult> GetSessions()
        {
            var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userId) || !Guid.TryParse(userId, out var uid)) return Unauthorized();

            var sessions = await _db.RefreshTokens
                .Where(rt => rt.UserId == uid && !rt.IsRevoked && rt.ExpiresAt > DateTime.UtcNow)
                .OrderByDescending(rt => rt.CreatedAt)
                .Select(rt => new
                {
                    id = rt.Id,
                    userAgent = rt.UserAgent,
                    ipAddress = rt.IpAddress,
                    createdAt = rt.CreatedAt,
                    expiresAt = rt.ExpiresAt,
                })
                .ToListAsync();

            return Ok(sessions);
        }

        // DELETE: api/auth/sessions/{id} — يسحب صلاحية جهاز معيّن بدون تغيير كلمة المرور
        [HttpDelete("sessions/{id}")]
        [Authorize]
        public async Task<ActionResult> RevokeSession(Guid id)
        {
            var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userId) || !Guid.TryParse(userId, out var uid)) return Unauthorized();

            var session = await _db.RefreshTokens.FirstOrDefaultAsync(rt => rt.Id == id);
            if (session == null) return NotFound();
            // ✅ ما يقدر أحد يسحب جلسة مستخدم ثاني — بس جلساته هو
            if (session.UserId != uid) return Forbid();

            session.IsRevoked = true;
            await _db.SaveChangesAsync();
            return Ok(new { message = "تم إنهاء الجلسة" });
        }

        // GET: api/auth/permissions
        [HttpGet("permissions")]
        [Authorize]
        public async Task<ActionResult<List<string>>> GetUserPermissions()
        {
            var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var user = await _db.Users
                .FirstOrDefaultAsync(u => u.Id.ToString() == userId);

            if (user == null) return Unauthorized();

            var permissions = await GetUserPermissionsAsync(user);
            return Ok(permissions);
        }

        // GET: api/auth/me
        [HttpGet("me")]
        [Authorize]
        public async Task<ActionResult<UserWithPermissionsDto>> GetCurrentUser()
        {
            var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var user = await _db.Users
                .Include(u => u.Clinic)
                .FirstOrDefaultAsync(u => u.Id.ToString() == userId);

            if (user == null) return Unauthorized();

            // جلب الصلاحيات
            var permissions = await GetUserPermissionsAsync(user);

            return Ok(new UserWithPermissionsDto
            {
                Id = user.Id,
                FullName = user.FullName,
                Email = user.Email,
                Role = user.Role,
                ClinicId = user.ClinicId,
                ClinicName = user.Clinic?.Name,
                Permissions = permissions,
            });
        }

        // POST: api/auth/seed-permissions
        [HttpPost("seed-permissions")]
        [Authorize(Roles = "SuperAdmin")]
        public async Task<ActionResult> SeedPermissions()
        {
            var added = await _roleSeedingService.SeedCorePermissions();
            return Ok($"تم إنشاء {added} صلاحية بنجاح");
        }

    }
}