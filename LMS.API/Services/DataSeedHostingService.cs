using Domain.Models.Entities;
using LMS.Infractructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace LMS.API.Services;

/// <summary>
/// Seeds the minimum data the application needs to start: the roles, the activity types
/// and a single administrator account. Teachers, students and courses are created by the
/// administrator through the application.
/// Runs in Development, and outside Development only when <c>SeedData:Enabled</c> is true.
/// </summary>
public class DataSeedHostingService : IHostedService
{
    private const string AdminRole = "Admin";
    private const string TeacherRole = "Teacher";
    private const string StudentRole = "Student";
    private const string DefaultAdminEmail = "admin@nova.test";

    private readonly IServiceProvider serviceProvider;
    private readonly IConfiguration configuration;
    private readonly ILogger<DataSeedHostingService> logger;

    public DataSeedHostingService(IServiceProvider serviceProvider, IConfiguration configuration, ILogger<DataSeedHostingService> logger)
    {
        this.serviceProvider = serviceProvider;
        this.configuration = configuration;
        this.logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = serviceProvider.CreateScope();

        var env = scope.ServiceProvider.GetRequiredService<IWebHostEnvironment>();
        if (!env.IsDevelopment() && !configuration.GetValue<bool>("SeedData:Enabled"))
        {
            logger.LogInformation("Seed data is disabled outside Development. Set SeedData:Enabled=true to create the admin account.");
            return;
        }

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        try
        {
            await EnsureRolesAsync(roleManager, [AdminRole, TeacherRole, StudentRole]);
            await EnsureActivityTypesAsync(dbContext, cancellationToken);
            await EnsureAdminAsync(userManager);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Data seed failed: {Message}", ex.Message);
            throw;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static async Task EnsureRolesAsync(RoleManager<IdentityRole> roleManager, string[] roleNames)
    {
        foreach (var roleName in roleNames)
        {
            if (await roleManager.RoleExistsAsync(roleName))
                continue;

            var result = await roleManager.CreateAsync(new IdentityRole { Name = roleName });
            if (!result.Succeeded)
                throw new InvalidOperationException(string.Join("\n", result.Errors.Select(e => e.Description)));
        }
    }

    private static async Task EnsureActivityTypesAsync(ApplicationDbContext dbContext, CancellationToken ct)
    {
        var wanted = new List<ActivityType>
        {
            new() { Name = "Lecture",    Description = "Instructor-led presentation or talk" },
            new() { Name = "Exercise",   Description = "Practical hands-on coding or problem-solving session" },
            new() { Name = "Assignment", Description = "Task submitted by a deadline" },
            new() { Name = "E-Learning", Description = "Self-paced online content or video material" },
            new() { Name = "Other",      Description = "Seminar, code review, presentation or other format" }
        };

        var existing = await dbContext.ActivityTypes.Select(t => t.Name).ToListAsync(ct);
        var missing = wanted.Where(w => !existing.Contains(w.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        if (missing.Count == 0)
            return;

        dbContext.ActivityTypes.AddRange(missing);
        await dbContext.SaveChangesAsync(ct);
    }

    private async Task EnsureAdminAsync(UserManager<ApplicationUser> userManager)
    {
        var email = configuration["SeedData:AdminEmail"];
        if (string.IsNullOrWhiteSpace(email))
            email = DefaultAdminEmail;

        var admin = await userManager.FindByEmailAsync(email);
        if (admin is null)
        {
            // "password" is the older Development User Secrets key, still accepted for existing setups.
            var password = configuration["SeedData:AdminPassword"] ?? configuration["password"];
            if (string.IsNullOrWhiteSpace(password))
                throw new InvalidOperationException("Configure the admin password as SeedData:AdminPassword (User Secrets or a deployment secret).");

            admin = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true };
            var created = await userManager.CreateAsync(admin, password);
            if (!created.Succeeded)
                throw new InvalidOperationException(string.Join("\n", created.Errors.Select(e => e.Description)));

            logger.LogInformation("Created admin account {Email}.", email);
        }

        if (!await userManager.IsInRoleAsync(admin, AdminRole))
        {
            var added = await userManager.AddToRoleAsync(admin, AdminRole);
            if (!added.Succeeded)
                throw new InvalidOperationException(string.Join("\n", added.Errors.Select(e => e.Description)));
        }
    }
}
