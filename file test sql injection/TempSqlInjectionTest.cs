using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using FruitShop.Models;

namespace FruitShop.Controllers
{
    public class TempSqlInjectionController : Controller
    {
        private readonly FruitShopContext _context;

        public TempSqlInjectionController(FruitShopContext context)
        {
            _context = context;
        }

        // Kích hoạt CA2100 + CA3001 (SqlCommand + dataflow từ input người dùng)
        [HttpGet]
        public IActionResult TestSqlCommand(string keyword)
        {
            var a = keyword;
            var sql = "SELECT * FROM products WHERE name = '" + a + "'";
            using var cmd = new SqlCommand(sql);
            return Ok();
        }

        // Kích hoạt EF1002 (EF Core FromSqlRaw dùng nội suy chuỗi $"...")
        [HttpGet]
        public IActionResult TestEfCoreRawSql(string keyword)
        {
            var r = _context.Products
                .FromSqlRaw($"SELECT * FROM products WHERE name = '{keyword}'")
                .ToList();
            return Ok(r.Count);
        }
    }
}
