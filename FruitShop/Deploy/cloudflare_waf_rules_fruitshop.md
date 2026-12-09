# Cloudflare WAF – Bộ Rule Chuẩn cho FruitShop (Gói Free: 5 Custom Rule + 1 Rate-Limit Rule)

**Cách dùng:** Vào Cloudflare Dashboard → **Security → WAF → Custom rules → Create rule → Edit expression** → dán từng biểu thức bên dưới → chọn Action.  
**Thứ tự ưu tiên (kéo thả):** `R1` → `R5` → `R2` → `R3` → `R4`.  
*(Tuần đầu nên đặt `R2`/`R3`/`R4` ở chế độ **Managed Challenge**, theo dõi **Security → Events** không thấy chặn nhầm thì chuyển sang **Block**.)*

---

## R1 – Chỉ cho phép IP Việt Nam (trừ bot xác thực & SePay Webhook thật) — `Block`
*(Route webhook thật trong `Controllers/CartController.cs` là `/Cart/SePayWebhook`)*
```text
(ip.src.country ne "VN" and not cf.client.bot and not http.request.uri.path in {"/Cart/SePayWebhook"})
```

---

## R2 – SQLi: Biểu thức luôn đúng (`N=N`, `<`, `>`, `LIKE`) & bẻ ngoặc nháy (không chặn nhầm `l'orange`) — `Block`
- Bỏ `contains "'or"` sau khi xóa khoảng trắng (nguyên nhân chặn nhầm `l'orange`).
- Bổ sung kiểm tra toán tử logic (` or `, `+or+`, `=or `, `'or `, ` and `...) đi kèm `>`, `<`, `=`, ` like ` để bắt luôn `1 or 2>1` và `or 'x' like 'x'`.
```text
(
  lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "0=0"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "1=1"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "2=2"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "3=3"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "4=4"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "5=5"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "6=6"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "7=7"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "8=8"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "9=9"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "'='"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "\"=\""
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "'--"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "\"--"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "'#"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "';"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "'||"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "'or="
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "'and="
  or (
    (
      lower(url_decode(url_decode(http.request.uri.query))) contains " or "
      or lower(url_decode(url_decode(http.request.uri.query))) contains "+or+"
      or lower(url_decode(url_decode(http.request.uri.query))) contains "=or "
      or lower(url_decode(url_decode(http.request.uri.query))) contains "=or+"
      or lower(url_decode(url_decode(http.request.uri.query))) contains "'or "
      or lower(url_decode(url_decode(http.request.uri.query))) contains "'or+"
      or lower(url_decode(url_decode(http.request.uri.query))) contains " and "
      or lower(url_decode(url_decode(http.request.uri.query))) contains "+and+"
      or lower(url_decode(url_decode(http.request.uri.query))) contains "'and "
    )
    and (
      lower(url_decode(url_decode(http.request.uri.query))) contains ">"
      or lower(url_decode(url_decode(http.request.uri.query))) contains "<"
      or lower(url_decode(url_decode(http.request.uri.query))) contains " like "
      or lower(url_decode(url_decode(http.request.uri.query))) contains "+like+"
      or lower(url_decode(url_decode(http.request.uri.query))) contains "'='"
      or lower(url_decode(url_decode(http.request.uri.query))) contains "=1"
    )
  )
)
```

---

## R3 – SQLi: UNION / Hàm thời gian / Lệnh hệ thống — `Block`
```text
(
  lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "unionselect"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "unionallselect"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "information_schema"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "@@version"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "sleep("
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "benchmark("
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "waitfordelay"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "xp_cmdshell"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "extractvalue("
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "updatexml("
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains "pg_sleep("
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains ";drop"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains ";exec"
  or lower(remove_bytes(url_decode(url_decode(http.request.uri.query)), "\x20\x09\x0a\x0d\x00\x2b\x2f\x2a")) contains ";insert"
)
```

---

## R4 – XSS + LFI/LFD + RFI/SSRF trên Query String — `Block`
*(Lưu ý: bỏ qua đường dẫn `/SiemSecurity` để không chặn nhầm nếu admin mở URL tìm log.)*
```text
    (
      not starts_with(lower(http.request.uri.path), "/siemsecurity")
      and (
        lower(url_decode(url_decode(http.request.uri.query))) contains "<script"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "</script"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "javascript:"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "vbscript:"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "data:text/html"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "onerror="
        or lower(url_decode(url_decode(http.request.uri.query))) contains "onload="
        or lower(url_decode(url_decode(http.request.uri.query))) contains "onclick="
        or lower(url_decode(url_decode(http.request.uri.query))) contains "onmouseover="
        or lower(url_decode(url_decode(http.request.uri.query))) contains "onfocus="
        or lower(url_decode(url_decode(http.request.uri.query))) contains "onmouseenter="
        or lower(url_decode(url_decode(http.request.uri.query))) contains "<iframe"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "<svg"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "<img"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "<body"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "<object"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "<embed"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "document.cookie"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "eval("
        or lower(url_decode(url_decode(http.request.uri.query))) contains "alert("
        or lower(url_decode(url_decode(http.request.uri.query))) contains "../"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "..\\"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "/etc/passwd"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "/etc/shadow"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "win.ini"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "boot.ini"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "web.config"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "appsettings"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "/.env"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "/.git"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "php://"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "file://"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "expect://"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "data://"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "ftp://"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "gopher://"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "169.254.169.254"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "localhost"
        or lower(url_decode(url_decode(http.request.uri.query))) contains "127.0.0.1"
      )
    )
```

---

## R5 – Scanner & Dò đường dẫn lệch công nghệ (`.php`/`.jsp` trên ASP.NET Core) — `Block`
*(Tạm tắt rule này khi bạn tự chạy sqlmap / OWASP ZAP kiểm thử lên site của mình.)*
```text
(
  lower(http.user_agent) contains "sqlmap"
  or lower(http.user_agent) contains "nikto"
  or lower(http.user_agent) contains "nmap"
  or lower(http.user_agent) contains "acunetix"
  or lower(http.user_agent) contains "nessus"
  or lower(http.user_agent) contains "masscan"
  or lower(http.user_agent) contains "zgrab"
  or lower(http.user_agent) contains "dirbuster"
  or lower(http.user_agent) contains "gobuster"
  or lower(http.user_agent) contains "ffuf"
  or lower(http.user_agent) contains "wpscan"
  or lower(http.user_agent) contains "nuclei"
  or lower(http.user_agent) contains "havij"
  or lower(http.user_agent) contains "netsparker"
  or lower(http.user_agent) contains "openvas"
  or http.request.uri.path.extension in {"php" "jsp" "cgi" "asp" "aspx" "bak" "sql" "ini" "env"}
  or lower(http.request.uri.path) contains "/wp-admin"
  or lower(http.request.uri.path) contains "/wp-login"
  or lower(http.request.uri.path) contains "/wp-content"
  or lower(http.request.uri.path) contains "/phpmyadmin"
  or lower(http.request.uri.path) contains "/xmlrpc"
  or lower(http.request.uri.path) contains "/cgi-bin"
  or lower(http.request.uri.path) contains "/.git"
  or lower(http.request.uri.path) contains "/.env"
  or lower(http.request.uri.path) contains "/.svn"
  or lower(http.request.uri.path) contains "/.ds_store"
)
```

---

## Rate Limiting Rule (1 rule gói Free) — Chống dò mật khẩu `/Home/Login`
*(Route đăng nhập thật của FruitShop là `/Home/Login`)*
- **Expression:**
  ```text
  (http.request.uri.path eq "/Home/Login" and http.request.method eq "POST")
  ```
- **Characteristics:** `IP`
- **Requests:** `5` | **Period:** `10 seconds` | **Action:** `Block` (10 giây)

---

## Tùy chọn nếu nâng lên gói Business (dùng `matches` regex thay cho R2 + R3)
```text
(lower(url_decode(url_decode(http.request.uri.query))) matches r"(?i)(?:\b(?:or|and|xor)\b|\|\|)\s*\(*\s*['\"`]?\w+['\"`]?\s*\)*\s*(?:=|<>|!=|<=|>=|<|>|\blike\b|\brlike\b|\bregexp\b)\s*\(*\s*['\"`]?\w+")
or (lower(url_decode(url_decode(http.request.uri.query))) matches r"(?i)['\"`]\s*(?:or|and|xor|\|\||;|--|#|/\*|\))")
or (lower(url_decode(url_decode(http.request.uri.query))) matches r"(?i)\bunion\b[\s(/*]+(?:all[\s(/*]+)?select\b|\b(?:sleep|benchmark|pg_sleep|extractvalue|updatexml)\s*\(|\bwaitfor\s+delay\b|information_schema|@@version|xp_cmdshell")
```

---

## Bộ Payload kiểm thử (kể cả 2 payload từng sót & truy vấn `l'orange`)
```text
/Products?search=' OR 1=1 --
/Products?search=' or 2=2--
/Products?id=1/**/OR/**/3=3
/Products?id=1%2520or%25209=9
/Products?search=1 or 2>1
/Products?search=or 'x' like 'x'
/Products?search=' OR 'a'='a'
/Products?search=' UNION SELECT null,version()--
/Products?search=<script>alert(1)</script>
/Products?search=%253Cscript%253E
/Files/Download?name=..\..\appsettings.json
/Products?u=php://filter/resource=x
/wp-login.php
/Products?search=l'orange   (Kỳ vọng: KHÔNG bị chặn nhầm - HTTP 200)
```
