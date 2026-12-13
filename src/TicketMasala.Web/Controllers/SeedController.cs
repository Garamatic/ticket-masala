using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TicketMasala.Domain.Common;
using TicketMasala.Domain.Entities;
using TicketMasala.Web.Data;

namespace TicketMasala.Web.Controllers;
// Seed controller only accessible to Admins in Development environment
[Authorize(Roles = "Admin")]
public class SeedController : Controller
{
    private readonly DbSeeder _seeder;
    private readonly ILogger<SeedController> _logger;
    private readonly IWebHostEnvironment _env;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly MasalaDbContext _context;

    public SeedController(
        DbSeeder seeder,
        ILogger<SeedController> logger,
        IWebHostEnvironment env,
        UserManager<ApplicationUser> userManager,
        MasalaDbContext context)
    {
        _seeder = seeder;
        _logger = logger;
        _env = env;
        _userManager = userManager;
        _context = context;
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RunSeed()
    {
        // Only allow in development environment
        if (!_env.IsDevelopment())
        {
            return NotFound();
        }

        try
        {
            await _seeder.SeedAsync();
            return Content("Database seeded successfully! Check the logs for details. You can now close this page and try logging in.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error seeding database");
            return StatusCode(500, "Error seeding database. Check server logs for details.");
        }
    }

    [HttpGet]
    public async Task<IActionResult> Debug()
    {
        if (!_env.IsDevelopment())
            return NotFound();

        var users = await _userManager.Users.ToListAsync();
        var debugInfo = new System.Text.StringBuilder();
        debugInfo.AppendLine($"Total Users: {users.Count}");
        debugInfo.AppendLine("----------------------------------------");

        foreach (var u in users)
        {
            debugInfo.AppendLine($"User: {u.UserName} | Email: {u.Email} | ID: {u.Id}");
            var roles = await _userManager.GetRolesAsync(u);
            debugInfo.AppendLine($"Roles: {string.Join(", ", roles)}");
            debugInfo.AppendLine("-");
        }

        return Content(debugInfo.ToString());
    }

    [HttpGet]
    public async Task<IActionResult> Index()
    {
        if (!_env.IsDevelopment())
        {
            return NotFound();
        }

        var userCount = await _context.Users.CountAsync();
        return View(userCount);
    }
}
