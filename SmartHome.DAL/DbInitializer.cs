using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using SmartHome.Domain.Entities;
using SmartHome.Domain.Enums;

namespace SmartHome.DAL;

/// <summary>
/// Clean production initializer: seeds ONLY 2 roles (Admin/Owner and FamilyMember),
/// security state and hub settings.
/// Zero pre-created rooms, zero fake devices, zero fake sensors, zero fake telemetry.
/// The user builds their real home structure (rooms -> real devices -> sensors -> flows) from scratch.
/// </summary>
public static class DbInitializer
{
    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100_000, HashAlgorithmName.SHA256, 32);
        return $"{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    public static async Task SeedAsync(SmartHomeDbContext db, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;

        if (!await db.Users.AnyAsync(ct))
        {
            db.Users.AddRange(
                new User
                {
                    Login = "admin",
                    PasswordHash = HashPassword("Admin123!"),
                    FullName = "Давискиба Максим Александрович",
                    Email = "admin@smarthome.local",
                    Role = UserRole.Admin,
                    IsActive = true,
                    CreatedAt = now
                },
                new User
                {
                    Login = "family",
                    PasswordHash = HashPassword("Family123!"),
                    FullName = "Член семьи",
                    Email = "family@smarthome.local",
                    Role = UserRole.FamilyMember,
                    IsActive = true,
                    CreatedAt = now
                }
            );
            await db.SaveChangesAsync(ct);
        }

        if (!await db.SecurityStates.AnyAsync(ct))
        {
            db.SecurityStates.Add(new SecurityState
            {
                IsArmed = false,
                Mode = "Снято с охраны",
                UpdatedAt = now,
                UpdatedBy = "Система"
            });
            await db.SaveChangesAsync(ct);
        }

        if (!await db.HubSettings.AnyAsync(ct))
        {
            db.HubSettings.Add(new HubSettings
            {
                Id = 1,
                MqttEnabled = false,
                MqttHost = "localhost",
                MqttPort = 1883,
                ReadingsRetentionDays = 10,
                EventsRetentionDays = 30,
                EnergyRetentionDays = 30,
                UpdatedAt = now
            });
            await db.SaveChangesAsync(ct);
        }
    }
}
