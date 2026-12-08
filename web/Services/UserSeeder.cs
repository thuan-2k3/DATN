
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using web.Models.Entities;

namespace web.Services
{
    public class UserSeeder
    {
        private readonly RetailFlowDBContext _db;
        private readonly IPasswordHasher<User> _passwordHasher;
        private readonly IConfiguration _configuration;

        public UserSeeder(
            RetailFlowDBContext db,
            IPasswordHasher<User> passwordHasher,
            IConfiguration configuration)
        {
            _db = db;
            _passwordHasher = passwordHasher;
            _configuration = configuration;
        }

        public async Task SeedUsersAsync()
        {
            var adminRole = await _db.Roles
                .FirstOrDefaultAsync(x => x.RoleName == "Admin");

            var staffRole = await _db.Roles
                .FirstOrDefaultAsync(x => x.RoleName == "Staff");

            if (adminRole == null || staffRole == null)
            {
                throw new Exception(
                    "Không tìm thấy quyền Admin hoặc Staff trong bảng Roles."
                );
            }

            var users = new[]
            {
                new
                {
                    FullName = "Quản trị viên",
                    Username = "admin",
                    Email = "admin@retailflow.com",
                    RoleId = adminRole.RoleId
                },
                new
                {
                    FullName = "Nguyễn Văn An",
                    Username = "staff01",
                    Email = "staff01@retailflow.com",
                    RoleId = staffRole.RoleId
                },
                new
                {
                    FullName = "Trần Thị Bình",
                    Username = "staff02",
                    Email = "staff02@retailflow.com",
                    RoleId = staffRole.RoleId
                },
                new
                {
                    FullName = "Lê Minh Cường",
                    Username = "staff03",
                    Email = "staff03@retailflow.com",
                    RoleId = staffRole.RoleId
                },
                new
                {
                    FullName = "Phạm Thị Dung",
                    Username = "staff04",
                    Email = "staff04@retailflow.com",
                    RoleId = staffRole.RoleId
                },
                new
                {
                    FullName = "Hoàng Văn Nam",
                    Username = "staff05",
                    Email = "staff05@retailflow.com",
                    RoleId = staffRole.RoleId
                },
                new
                {
                    FullName = "Nguyễn Thị Hoa",
                    Username = "staff06",
                    Email = "staff06@retailflow.com",
                    RoleId = staffRole.RoleId
                },
                new
                {
                    FullName = "Trần Văn Hùng",
                    Username = "staff07",
                    Email = "staff07@retailflow.com",
                    RoleId = staffRole.RoleId
                },
                new
                {
                    FullName = "Võ Thị Mai",
                    Username = "staff08",
                    Email = "staff08@retailflow.com",
                    RoleId = staffRole.RoleId
                },
                new
                {
                    FullName = "Đặng Quốc Bảo",
                    Username = "staff09",
                    Email = "staff09@retailflow.com",
                    RoleId = staffRole.RoleId
                }
            };

            foreach (var item in users)
            {
                bool exists = await _db.Users
                    .AnyAsync(x => x.Username == item.Username);

                if (exists)
                    continue;

                var password =
                    _configuration[$"BootstrapUsers:{item.Username}:Password"];

                if (string.IsNullOrWhiteSpace(password))
                {
                    throw new InvalidOperationException(
                        "Bootstrap user seeding is enabled but a required password is not configured.");
                }

                var user = new User
                {
                    RoleId = item.RoleId,
                    FullName = item.FullName,
                    Username = item.Username,
                    Email = item.Email,
                    IsActive = true,
                    CreatedAt = DateTime.Now
                };

                user.PasswordHash = _passwordHasher.HashPassword(
                    user,
                    password
                );

                _db.Users.Add(user);
            }

            await _db.SaveChangesAsync();
        }
    }
}
