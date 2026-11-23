using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartHome.Web.Models;

namespace SmartHome.Web.Controllers;

[Authorize]
public class HomeController : Controller
{
    public IActionResult Index() => View();
    public IActionResult Devices() => View();
    public IActionResult Lighting() => View();
    public IActionResult Climate() => View();
    public IActionResult Security() => View();
    public IActionResult Sensors() => View();
    public IActionResult Scenarios() => View();
    public IActionResult Energy() => View();
    public IActionResult Events() => View();
    public IActionResult Reports() => View();

    [Authorize(Roles = "Admin")]
    public IActionResult Integrations() => View();

    [Authorize(Roles = "Admin")]
    public IActionResult Users() => View();

    [AllowAnonymous]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error(int? code = null)
    {
        ViewBag.StatusCode = code ?? 500;
        return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
    }
}
