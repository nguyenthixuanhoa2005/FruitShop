(function () {
    'use strict';

    const THREAT_RULES = [
        { name: 'Thẻ <script>', regex: /<\s*\/?\s*script\b[^>]*>/gi },
        { name: 'Thẻ nhúng nguy hiểm (iframe/object/embed/svg)', regex: /<\s*\/?\s*(iframe|object|embed|applet|svg|math|base|meta|link|form|style)\b[^>]*>/gi },
        { name: 'Thuộc tính sự kiện JS (on*=)', regex: /\bon(?:abort|afterprint|animation\w+|auxclick|before\w+|blur|canplay\w*|change|click|close|contextmenu|copy|cuechange|cut|dblclick|drag\w*|drop|durationchange|emptied|ended|error|focus\w*|formdata|fullscreen\w*|hashchange|input|invalid|key\w+|load\w*|lostpointercapture|message\w*|mouse\w+|offline|online|page\w+|paste|pause|play\w*|pointer\w+|popstate|progress|ratechange|reset|resize|scroll\w*|search|seek\w*|select\w*|show|stalled|storage|submit|suspend|timeupdate|toggle|touch\w+|transition\w+|unload|volumechange|waiting|wheel|srcdoc|formaction)\s*=/gi },
        { name: 'Giao thức nguy hiểm (javascript:/vbscript:/data:)', regex: /(?:javascript|vbscript)\s*:|data\s*:\s*(?:text\/html|application\/xhtml\+xml|image\/svg\+xml)/gi },
        { name: 'Hàm thực thi script (eval/expression/cookie)', regex: /\b(?:eval|setTimeout|setInterval|Function)\s*\(|expression\s*\(|document\s*\.\s*(?:cookie|write|writeln)|window\s*\.\s*location/gi }
    ];

    const BLOCK_TAG_REGEX = /<\s*(script|style|iframe|object|embed|applet|svg|math)\b[^>]*>[\s\S]*?<\s*\/\s*\1\s*>/gi;
    const SINGLE_DANGEROUS_TAG_REGEX = /<\s*\/?\s*(script|style|iframe|object|embed|applet|svg|math|base|meta|link|form)\b[^>]*>/gi;
    const EVENT_ATTR_REGEX = /\s*\bon(?:abort|afterprint|animation\w+|auxclick|before\w+|blur|canplay\w*|change|click|close|contextmenu|copy|cuechange|cut|dblclick|drag\w*|drop|durationchange|emptied|ended|error|focus\w*|formdata|fullscreen\w*|hashchange|input|invalid|key\w+|load\w*|lostpointercapture|message\w*|mouse\w+|offline|online|page\w+|paste|pause|play\w*|pointer\w+|popstate|progress|ratechange|reset|resize|scroll\w*|search|seek\w*|select\w*|show|stalled|storage|submit|suspend|timeupdate|toggle|touch\w+|transition\w+|unload|volumechange|waiting|wheel|srcdoc|formaction)\s*=\s*(?:"[^"]*"|'[^']*'|[^\s>]+)?/gi;
    const DANGEROUS_SCHEME_REGEX = /(?:javascript|vbscript)\s*:[^\s"'<>]*|data\s*:\s*(?:text\/html|application\/xhtml\+xml|image\/svg\+xml)[^\s"'<>]*/gi;
    const CSS_EXPRESSION_REGEX = /expression\s*\([^)]*\)/gi;

    // 1. Nâng cao nhận thức người dùng: Cảnh báo Self-XSS trong Console khi mở F12
    function logConsoleSecurityWarning() {
        try {
            if (typeof console === 'undefined' || !console.log) return;

            console.log(
                '%cDỪNG LẠI!',
                'color: #dc2626; font-size: 46px; font-weight: 900; text-shadow: 1px 1px 0 #111827;'
            );
            console.log(
                '%cĐây là tính năng trình duyệt dành cho nhà phát triển (DevTools).',
                'color: #111827; font-size: 16px; font-weight: 700;'
            );
            console.log(
                '%cNếu có ai đó yêu cầu bạn sao chép và dán mã lệnh vào đây để "nhận khuyến mãi", "mở khóa tính năng" hoặc "hack tài khoản", ĐÓ LÀ LỪA ĐẢO (tấn công Self-XSS)!',
                'color: #b91c1c; font-size: 15px; font-weight: 600;'
            );
            console.log(
                '%cViệc dán mã JavaScript lạ vào Console có thể khiến kẻ xấu đánh cắp phiên đăng nhập, thông tin cá nhân hoặc thực hiện đơn hàng trái phép thay bạn.\nKhông bao giờ chia sẻ Cookie/Token hoặc chạy mã không rõ nguồn gốc.\nTìm hiểu thêm tại: /Home/SecurityPolicy | Báo cáo sự cố: /Home/ReportIncident',
                'color: #374151; font-size: 13px; line-height: 1.6;'
            );
        } catch (e) {
            // Không làm gián đoạn ứng dụng nếu trình duyệt hạn chế console styling
        }
    }

    function setupDevToolsAwareness() {
        logConsoleSecurityWarning();

        let devtoolsWasOpen = false;
        const threshold = 160;
        window.addEventListener('resize', function () {
            const widthOpen = (window.outerWidth - window.innerWidth) > threshold;
            const heightOpen = (window.outerHeight - window.innerHeight) > threshold;
            const isOpen = widthOpen || heightOpen;
            if (isOpen && !devtoolsWasOpen) {
                devtoolsWasOpen = true;
                logConsoleSecurityWarning();
            } else if (!isOpen) {
                devtoolsWasOpen = false;
            }
        });
    }

    // 2. Bộ lọc XSS cho phần soạn thảo văn bản & escape HTML an toàn
    function escapeHtml(value) {
        if (value === null || value === undefined) return '';
        return String(value)
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#39;');
    }

    function detectThreats(input) {
        if (!input || typeof input !== 'string') return [];
        const threats = [];
        for (const rule of THREAT_RULES) {
            rule.regex.lastIndex = 0;
            if (rule.regex.test(input) && !threats.includes(rule.name)) {
                threats.push(rule.name);
            }
        }
        return threats;
    }

    function sanitizeEditorText(input) {
        if (!input || typeof input !== 'string') {
            return { sanitized: input || '', wasMalicious: false, threats: [] };
        }

        const threats = detectThreats(input);
        let cleaned = input.replace(/[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]/g, '');

        for (let pass = 0; pass < 5; pass++) {
            const prev = cleaned;
            cleaned = cleaned
                .replace(BLOCK_TAG_REGEX, '')
                .replace(SINGLE_DANGEROUS_TAG_REGEX, '')
                .replace(EVENT_ATTR_REGEX, '')
                .replace(DANGEROUS_SCHEME_REGEX, '')
                .replace(CSS_EXPRESSION_REGEX, '');
            if (cleaned === prev) break;
        }

        const wasMalicious = threats.length > 0 || cleaned !== input;
        return { sanitized: cleaned, wasMalicious: threats.length > 0 && wasMalicious, threats };
    }

    let lastAlertAt = 0;
    function notifyXssWarning(message) {
        const now = Date.now();
        if (now - lastAlertAt < 1500) return;
        lastAlertAt = now;

        if (window.Swal) {
            window.Swal.fire({
                icon: 'warning',
                title: 'Cảnh báo bảo mật (XSS)',
                text: message,
                confirmButtonColor: '#d97706',
                confirmButtonText: 'Đã hiểu'
            });
            return;
        }

        let toastWrap = document.getElementById('xssGlobalToastWrap');
        if (!toastWrap) {
            toastWrap = document.createElement('div');
            toastWrap.id = 'xssGlobalToastWrap';
            toastWrap.style.cssText = 'position:fixed;top:20px;right:20px;z-index:10050;max-width:380px;';
            document.body.appendChild(toastWrap);
        }

        const toast = document.createElement('div');
        toast.style.cssText = 'background:#fef3c7;color:#92400e;border:1px solid #f59e0b;border-radius:10px;padding:12px 16px;font-size:13px;font-weight:600;box-shadow:0 10px 25px rgba(0,0,0,0.2);margin-bottom:8px;';
        toast.textContent = message;
        toastWrap.appendChild(toast);
        setTimeout(() => toast.remove(), 5000);
    }

    function getOrCreateEditorWarningBox(el) {
        if (el.dataset.xssWarningId) {
            const existing = document.getElementById(el.dataset.xssWarningId);
            if (existing) return existing;
        }

        const boxId = 'xss-warn-' + Math.random().toString(36).slice(2, 10);
        el.dataset.xssWarningId = boxId;

        const box = document.createElement('div');
        box.id = boxId;
        box.setAttribute('role', 'alert');
        box.style.cssText = 'display:none;margin-top:6px;padding:8px 12px;border-radius:8px;background:#fef2f2;border:1px solid #fca5a5;color:#b91c1c;font-size:12px;font-weight:600;line-height:1.45;';
        el.insertAdjacentElement('afterend', box);
        return box;
    }

    function filterEditorElement(el, showPopup) {
        const current = el.value || '';
        const result = sanitizeEditorText(current);
        if (!result.wasMalicious) {
            return false;
        }

        el.value = result.sanitized;
        const msg = `Cảnh báo: Phát hiện mã độc (${result.threats.join(', ')}) trong nội dung soạn thảo. Hệ thống đã tự động loại bỏ để bảo vệ an toàn!`;

        const box = getOrCreateEditorWarningBox(el);
        box.textContent = msg;
        box.style.display = 'block';

        if (showPopup) {
            notifyXssWarning(msg);
        }
        return true;
    }

    function attachEditorFilter(el) {
        if (!el || el.dataset.xssEditorBound === '1') return;
        el.dataset.xssEditorBound = '1';

        el.addEventListener('paste', function () {
            setTimeout(() => filterEditorElement(el, true), 0);
        });

        el.addEventListener('input', function () {
            const threats = detectThreats(el.value || '');
            if (threats.length > 0) {
                filterEditorElement(el, true);
            }
        });

        el.addEventListener('blur', function () {
            filterEditorElement(el, false);
        });

        const form = el.closest('form');
        if (form && form.dataset.xssFormBound !== '1') {
            form.dataset.xssFormBound = '1';
            form.addEventListener('submit', function () {
                const editors = form.querySelectorAll('textarea[data-xss-editor="true"], #productDescription, #reviewComment, #Description, #note');
                editors.forEach(editor => filterEditorElement(editor, true));
            });
        }
    }

    function initEditorFilters() {
        const selector = [
            'textarea[data-xss-editor="true"]',
            '#productDescription',
            '#reviewComment',
            '#Description',
            '#note',
            '#receiptNote'
        ].join(',');

        document.querySelectorAll(selector).forEach(attachEditorFilter);
    }

    window.FruitShopXss = {
        escapeHtml: escapeHtml,
        detectThreats: detectThreats,
        sanitizeEditorText: sanitizeEditorText,
        notifyXssWarning: notifyXssWarning,
        attachEditorFilter: attachEditorFilter,
        logConsoleSecurityWarning: logConsoleSecurityWarning
    };

    setupDevToolsAwareness();
    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', initEditorFilters);
    } else {
        initEditorFilters();
    }
})();
