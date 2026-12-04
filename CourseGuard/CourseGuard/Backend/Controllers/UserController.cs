using System;
using System.Collections.Generic;
using CourseGuard.Backend.Data;
using CourseGuard.Backend.Models;
using CourseGuard.Backend.Security;
using CourseGuard.Backend.Services;
using Npgsql;
using System.Linq;
namespace CourseGuard.Backend.Controllers
{
    public class UserController
    {
        private readonly CourseGuardDbContext _dbContext;
        public string LastErrorMessage { get; private set; } = string.Empty;

        public UserController(CourseGuardDbContext dbContext)
        {
            _dbContext = dbContext;
        }

        // Placeholder methods to replace the former IUserService
        public List<UserModel> SearchUsers(string username, string fullName, string email, string status, string role)
        {
            return SearchUsersAsync(username, fullName, email, status, role).GetAwaiter().GetResult();
        }

        public async Task<List<UserModel>> SearchUsersAsync(
            string username,
            string fullName,
            string email,
            string status,
            string role,
            CancellationToken cancellationToken = default)
        {
            List<UserModel> users;
            if (ServerApiClient.Enabled)
            {
                string safeStatus = string.IsNullOrWhiteSpace(status) ? "ALL" : status;
                string safeRole = string.IsNullOrWhiteSpace(role) ? "ALL" : role;
                users = await ServerApiClient.GetAsync<List<UserModel>>(
                    $"api/admin/users?status={Uri.EscapeDataString(safeStatus)}&role={Uri.EscapeDataString(safeRole)}",
                    cancellationToken) ?? new List<UserModel>();
            }
            else
            {
                if (!UserSessionContext.IsAdmin())
                {
                    LastErrorMessage = "Bạn không có quyền truy cập danh sách người dùng.";
                    return new List<UserModel>();
                }

                users = await Task.Run(() => _dbContext.SearchUsers(status, role), cancellationToken);
            }

            if (!string.IsNullOrWhiteSpace(username))
            {
                string searchUsername = username.ToLower();
                users = users.Where(u => u.Username != null && u.Username.ToLower().Contains(searchUsername)).ToList();
            }

            if (!string.IsNullOrWhiteSpace(fullName))
            {
                string searchFullName = fullName.ToLower();
                users = users.Where(u => u.FullName != null && u.FullName.ToLower().Contains(searchFullName)).ToList();
            }

            if (!string.IsNullOrWhiteSpace(email))
            {
                string searchEmail = email.ToLower();
                users = users.Where(u => u.Email != null && u.Email.ToLower().Contains(searchEmail)).ToList();
            }

            return users;
        }

        public List<UserModel> GetByRole(string role)
        {
            if (ServerApiClient.Enabled) return ServerApiClient.GetAsync<List<UserModel>>($"api/admin/users/by-role/{Uri.EscapeDataString(role)}").GetAwaiter().GetResult();
            if (!UserSessionContext.IsAdmin())
            {
                LastErrorMessage = "Bạn không có quyền xem dữ liệu theo vai trò.";
                return new List<UserModel>();
            }

            return _dbContext.GetUsersByRole(role);
        }

        public object? GetDashboardData()
        {
            return null;
        }

        public string AddUser(UserModel user, string password)
        {
            if (ServerApiClient.Enabled) return ServerApiClient.PostAsync<string>("api/admin/users", new { user.Username, user.FullName, user.Email, user.Role, Status = string.IsNullOrWhiteSpace(user.Status) ? "ACTIVE" : user.Status, password }).GetAwaiter().GetResult();
            LastErrorMessage = string.Empty;
            if (!UserSessionContext.IsAdmin())
            {
                return "Forbidden";
            }

            if (string.IsNullOrWhiteSpace(user.Username) ||
                string.IsNullOrWhiteSpace(user.Email) ||
                string.IsNullOrWhiteSpace(password) ||
                string.IsNullOrWhiteSpace(user.Role))
            {
                return "ValidationError";
            }

            if (password.Length < 6)
            {
                return "ValidationError";
            }

            if (UserIdentityBloomIndex.UsernameExists(_dbContext, user.Username))
            {
                LastErrorMessage = "Tên đăng nhập đã tồn tại.";
                return "Conflict";
            }

            if (UserIdentityBloomIndex.EmailExists(_dbContext, user.Email))
            {
                LastErrorMessage = "Email đã tồn tại.";
                return "Conflict";
            }

            user.Status = string.IsNullOrWhiteSpace(user.Status) ? "ACTIVE" : user.Status.ToUpperInvariant();
            user.Role = user.Role.ToUpperInvariant();

            try
            {
                string passwordHash = PasswordHasher.HashPassword(password);
                _dbContext.InsertUser(user, passwordHash);
                var createdUser = _dbContext.GetUserByUsername(user.Username);
                UserIdentityBloomIndex.RegisterUserIdentity(user.Username, user.Email);
                _dbContext.LogUserActivity(UserSessionContext.CurrentUserId, "ADMIN_ADD_USER", $"Admin tạo tài khoản: {user.Username}", string.Empty);
                return createdUser == null ? "UnexpectedError" : "Success";
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                LastErrorMessage = "Tên đăng nhập hoặc email đã tồn tại.";
                return "Conflict";
            }
            catch (Exception ex)
            {
                LastErrorMessage = ex.Message;
                return "UnexpectedError";
            }
        }

        public bool DeleteUser(int userId)
        {
            if (ServerApiClient.Enabled) return ServerApiClient.PostAsync<bool>($"api/admin/users/{userId}/delete", new { }).GetAwaiter().GetResult();
            LastErrorMessage = string.Empty;
            if (!UserSessionContext.IsAdmin())
            {
                LastErrorMessage = "Bạn không có quyền xóa người dùng.";
                return false;
            }

            try
            {
                bool deleted = _dbContext.DeleteUser(userId);
                if (!deleted)
                {
                    LastErrorMessage = "Không thể xóa user (có thể là tài khoản ADMIN hoặc user không tồn tại).";
                }
                else
                {
                    _dbContext.LogUserActivity(UserSessionContext.CurrentUserId, "ADMIN_DELETE_USER", $"Admin xóa tài khoản ID={userId}", string.Empty);
                }
                return deleted;
            }
            catch (Exception ex)
            {
                LastErrorMessage = $"Không thể xóa user do ràng buộc dữ liệu: {ex.Message}";
                return false;
            }
        }

        public List<UserModel> GetPendingRequests()
        {
            if (ServerApiClient.Enabled) return ServerApiClient.GetAsync<List<UserModel>>("api/admin/users/pending").GetAwaiter().GetResult();
            // Lấy danh sách user có status là PENDING hoặc RESET_REQUEST
            return _dbContext.GetUsersByStatus("PENDING", "RESET_REQUEST");
        }

        public AdminDashboardMetricsModel GetAdminDashboardMetrics()
        {
            return _dbContext.GetAdminDashboardMetrics();
        }

        public List<RecentUserActivityModel> GetRecentAuthActivities(int limit = 20)
        {
            return _dbContext.GetRecentUserActivities(limit);
        }

        public bool ApproveUserRequest(int userId, string action)
        {
            return ApproveUserRequestAsync(userId, action).GetAwaiter().GetResult();
        }

        public async Task<bool> ApproveUserRequestAsync(int userId, string action, CancellationToken cancellationToken = default)
        {
            if (ServerApiClient.Enabled)
            {
                if (action == "RESET")
                    return await ServerApiClient.PostAsync<bool>($"api/admin/users/{userId}/reset-request", new { }, cancellationToken);
                return await ServerApiClient.PostAsync<bool>($"api/admin/users/{userId}/status", new { action }, cancellationToken);
            }

            LastErrorMessage = string.Empty;
            if (!UserSessionContext.IsAdmin())
            {
                LastErrorMessage = "Bạn không có quyền duyệt yêu cầu người dùng.";
                return false;
            }

            if (action == "APPROVE")
            {
                return ApproveRegistration(userId);
            }
            else if (action == "RESET")
            {
                var user = _dbContext.GetUserById(userId);
                if (user == null || string.IsNullOrWhiteSpace(user.Email))
                {
                    LastErrorMessage = "Không tìm thấy user hoặc user chưa có email.";
                    return false;
                }

                string temporaryPassword = GenerateTemporaryPassword();
                DateTime tempPasswordExpiresAt = DateTime.Now.AddHours(24);
                string emailBody =
                    $"Xin chao {user.FullName},\n\n" +
                    "Admin da duyet yeu cau quen mat khau cho tai khoan CourseGuard cua ban.\n" +
                    $"Mat khau tam thoi cua ban la: {temporaryPassword}\n" +
                    $"Mat khau tam thoi het han luc: {tempPasswordExpiresAt:dd/MM/yyyy HH:mm}.\n\n" +
                    "Vui long dang nhap va doi mat khau ngay sau khi vao he thong.\n\n" +
                    "CourseGuard Admin";

                var emailResult = await EmailQueueService.QueueEmail(
                    user.Email,
                    "CourseGuard - Cap lai mat khau",
                    emailBody);

                if (!emailResult.Success)
                {
                    LastErrorMessage = string.IsNullOrWhiteSpace(emailResult.ErrorMessage)
                        ? "Không gửi được email cấp lại mật khẩu."
                        : emailResult.ErrorMessage;
                    return false;
                }

                string passwordHash = PasswordHasher.HashPassword(temporaryPassword);
                _dbContext.UpdateUserPassword(userId, passwordHash, tempPasswordExpiresAt);
                _dbContext.UpdateUserStatus(userId, "ACTIVE");
                _dbContext.LogUserActivity(userId, "FORGOT_PASSWORD_APPROVED", $"Admin da gui mat khau tam thoi cho: {user.Username}", string.Empty);

                return true;
            }
            else if (action == "REJECT")
            {
                _dbContext.UpdateUserStatus(userId, "REJECTED");
                _dbContext.LogUserActivity(UserSessionContext.CurrentUserId, "ADMIN_REJECT_USER_REQUEST", $"Admin tu choi yeu cau nguoi dung ID={userId}", string.Empty);
                return true;
            }

            LastErrorMessage = "Action không hợp lệ.";
            return false;
        }

        private static string GenerateTemporaryPassword()
        {
            return $"CG{Guid.NewGuid():N}".Substring(0, 10);
        }

        public bool ApproveRegistration(int userId)
        {
            if (ServerApiClient.Enabled) return ServerApiClient.PostAsync<bool>($"api/admin/users/{userId}/status", new { action = "APPROVE" }).GetAwaiter().GetResult();
            if (!UserSessionContext.IsAdmin())
            {
                LastErrorMessage = "Bạn không có quyền kích hoạt tài khoản.";
                return false;
            }

            try
            {
                _dbContext.UpdateUserStatus(userId, "ACTIVE");
                _dbContext.LogUserActivity(UserSessionContext.CurrentUserId, "ADMIN_APPROVE_REGISTRATION", $"Admin phe duyet dang ky cho nguoi dung ID={userId}", string.Empty);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool ResetUserPassword(int userId, string newPassword)
        {
            if (ServerApiClient.Enabled) return ServerApiClient.PostAsync<bool>($"api/admin/users/{userId}/password", new { password = newPassword }).GetAwaiter().GetResult();
            if (!UserSessionContext.IsAdmin())
            {
                LastErrorMessage = "Bạn không có quyền đặt lại mật khẩu.";
                return false;
            }

            try
            {
                string passwordHash = PasswordHasher.HashPassword(newPassword);
                _dbContext.UpdateUserPassword(userId, passwordHash);
                _dbContext.UpdateUserStatus(userId, "ACTIVE"); // Chuyển về ACTIVE sau khi reset
                _dbContext.LogUserActivity(UserSessionContext.CurrentUserId, "ADMIN_RESET_PASSWORD", $"Admin dat lai mat khau cho nguoi dung ID={userId}", string.Empty);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
