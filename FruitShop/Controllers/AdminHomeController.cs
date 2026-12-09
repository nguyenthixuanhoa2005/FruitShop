using System.Diagnostics;
using FruitShop.Filters;
using FruitShop.Models;
using FruitShop.Services;
using Microsoft.AspNetCore.Mvc;

namespace FruitShop.Controllers
{
    [AdminSecurityFilter(Permission = FruitShop.Services.Permissions.DashboardView)]
    public class AdminHomeController : Controller
    {
        private readonly ILogger<AdminHomeController> _logger;
        private readonly AuthTokenService _authTokenService;

        public AdminHomeController(ILogger<AdminHomeController> logger, AuthTokenService authTokenService)
        {
            _logger = logger;
            _authTokenService = authTokenService;
        }

        public IActionResult Index()
        {
            return RedirectToAction("Index", "Dashboard");
        }

        public IActionResult Privacy()
        {
            return View();
        }

        public IActionResult Logout()
        {
            _authTokenService.ClearAuthCookies(HttpContext);
            return RedirectToAction("Index", "Home");
        }

        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Error()
        {
            return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
        }
    }
}
