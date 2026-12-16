// الزر الذي يفتح قائمة: aria-expanded وaria-controls تُضبط من هنا (3.4) فلا تحتاج كل قائمة إلى سمات يدوية
function fkSyncExpanded(menuId, open) {
  document.querySelectorAll('[onclick*="' + menuId + '"]').forEach((btn) => {
    btn.setAttribute("aria-expanded", open ? "true" : "false");
    if (!btn.hasAttribute("aria-controls")) btn.setAttribute("aria-controls", menuId);
  });
}

function toggleDropdown(id, event) {
  if (event) event.stopPropagation();

  const menu = document.getElementById(id);
  if (!menu) return;

  document.querySelectorAll(".dropdown-list").forEach((item) => {
    if (item !== menu && item.classList.contains("show")) { item.classList.remove("show"); if (item.id) fkSyncExpanded(item.id, false); }
  });

  const open = menu.classList.toggle("show");
  fkSyncExpanded(id, open);
}

function toggleMobileMenu(event) {
  if (event) event.stopPropagation();

  const nav = document.getElementById("navContent");
  if (!nav) return;
  const open = nav.classList.toggle("show");
  document.querySelectorAll(".mobile-menu-btn").forEach((b) => b.setAttribute("aria-expanded", open ? "true" : "false"));
}

// Escape يغلق أي قائمة مفتوحة ويعيد التركيز إلى زرها (3.4)
document.addEventListener("keydown", (event) => {
  if (event.key !== "Escape") return;
  let closed = false;
  document.querySelectorAll(".dropdown-list.show").forEach((item) => {
    item.classList.remove("show");
    if (item.id) { fkSyncExpanded(item.id, false); const btn = document.querySelector('[onclick*="' + item.id + '"]'); if (btn) btn.focus(); }
    closed = true;
  });
  const nav = document.getElementById("navContent");
  if (nav && nav.classList.contains("show")) { nav.classList.remove("show"); document.querySelectorAll(".mobile-menu-btn").forEach((b) => { b.setAttribute("aria-expanded", "false"); b.focus(); }); closed = true; }
  if (closed) event.preventDefault();
});
document.addEventListener("DOMContentLoaded", () => {
  document.querySelectorAll('[onclick*="toggleDropdown("]').forEach((btn) => {
    const m = /toggleDropdown\('([^']+)'/.exec(btn.getAttribute("onclick") || "");
    if (!m) return;
    btn.setAttribute("aria-expanded", "false");
    if (!btn.hasAttribute("aria-controls")) btn.setAttribute("aria-controls", m[1]);
    if (!btn.hasAttribute("aria-haspopup")) btn.setAttribute("aria-haspopup", "true");
  });
});

document.addEventListener("click", (event) => {
  if (!event.target.closest(".custom-dropdown")) {
    document.querySelectorAll(".dropdown-list").forEach((item) => {
      item.classList.remove("show");
    });
  }

  const link = event.target.closest("[data-close-menu]");
  const nav = document.getElementById("navContent");
  if (link && nav && window.innerWidth <= 1400) nav.classList.remove("show");
});

window.addEventListener("resize", () => {
  const nav = document.getElementById("navContent");
  if (nav && window.innerWidth > 1400) nav.classList.remove("show");
});

document.addEventListener("DOMContentLoaded", () => {
  const nav = document.getElementById("navContent");
  if (nav) nav.classList.remove("show");
});

// ===== حفظ الفرصة / إلغاء الحفظ (الأزرار ذات data-save-opportunity، انظر Views/Shared/_SaveButton.cshtml) =====
document.addEventListener('click', function (e) {
    var btn = e.target.closest('[data-save-opportunity]');
    if (!btn) return;
    e.preventDefault();

    var tokenInput = document.querySelector('input[name="__RequestVerificationToken"]');
    if (!tokenInput) return;

    btn.disabled = true;
    fetch('/Opportunity/ToggleSave/' + btn.getAttribute('data-save-opportunity'), {
        method: 'POST',
        headers: { 'RequestVerificationToken': tokenInput.value },
        credentials: 'same-origin'
    })
        .then(function (r) { if (!r.ok) throw new Error(r.status); return r.json(); })
        .then(function (data) {
            var label = data.saved ? btn.getAttribute('data-label-saved') : btn.getAttribute('data-label-save');
            btn.classList.toggle('is-saved', data.saved);
            btn.setAttribute('aria-pressed', data.saved ? 'true' : 'false');
            btn.title = label;
            btn.setAttribute('aria-label', label);
            var icon = btn.querySelector('i');
            if (icon) icon.className = data.saved ? 'bi bi-bookmark-fill' : 'bi bi-bookmark';
        })
        .catch(function () { })
        .finally(function () { btn.disabled = false; });
});

// ===== عدّاد أحداث المتصفح (خطة النمو): نقرات المشاركة وخطوات البوصلة → /api/site/signal (أسماء محددة سلفًا في الخادم) =====
function fkSignal(name, label) {
    try {
        var body = new URLSearchParams({ name: name, label: String(label) });
        if (navigator.sendBeacon) navigator.sendBeacon('/api/site/signal', body);
        else fetch('/api/site/signal', { method: 'POST', body: body, keepalive: true, credentials: 'same-origin' }).catch(function () { });
    } catch (err) { }
}

// ===== أزرار متابعة قنواتنا (_FollowCard والتذييل): عدّ النقرة «القناة.المكان»، والرابط يفتح كالمعتاد =====
document.addEventListener('click', function (e) {
    var btn = e.target.closest('[data-follow]');
    if (!btn) return;
    fkSignal('follow.click', btn.getAttribute('data-follow') + '.' + btn.getAttribute('data-place'));
});

// ===== أزرار المشاركة (Views/Shared/_ShareBar.cshtml): عدّ النقرة، نسخ الرابط، والمشاركة الأصلية على الهاتف =====
document.addEventListener('DOMContentLoaded', function () {
    if (!navigator.share) return;
    document.querySelectorAll('[data-share="native"]').forEach(function (el) { el.hidden = false; });
});
document.addEventListener('click', function (e) {
    var btn = e.target.closest('[data-share]');
    if (!btn) return;
    var network = btn.getAttribute('data-share');
    fkSignal('share.click', network);

    if (network === 'native') {
        e.preventDefault();
        navigator.share({ title: btn.getAttribute('data-title'), text: btn.getAttribute('data-text'), url: btn.getAttribute('data-url') }).catch(function () { });
        return;
    }
    if (network !== 'copy') return; // بقية الأزرار روابط عادية تفتح الشبكة

    e.preventDefault();
    var url = btn.getAttribute('data-url');
    var label = btn.querySelector('span');
    var original = label ? label.textContent : '';
    function done() {
        if (!label) return;
        label.textContent = btn.getAttribute('data-done');
        btn.classList.add('is-done');
        setTimeout(function () { label.textContent = original; btn.classList.remove('is-done'); }, 2000);
    }
    function fallback() {
        // متصفحات قديمة أو صفحة بلا https: حقل مؤقت ثم أمر النسخ القديم
        var input = document.createElement('input');
        input.value = url;
        document.body.appendChild(input);
        input.select();
        try { document.execCommand('copy'); done(); } catch (err) { }
        input.remove();
    }
    if (navigator.clipboard && navigator.clipboard.writeText) navigator.clipboard.writeText(url).then(done, fallback);
    else fallback();
});

// ===== جرس الإشعارات (زر notifMenu في _Layout): جلب القائمة عند الفتح ثم تعليم الكل مقروءًا =====
var fkNotifLoaded = false;
function fkLoadNotifications() {
    var menu = document.getElementById('notifMenu');
    if (!menu || fkNotifLoaded) return;
    fkNotifLoaded = true;

    fetch('/Notifications/Menu', { credentials: 'same-origin' })
        .then(function (r) { if (!r.ok) throw new Error(r.status); return r.text(); })
        .then(function (html) {
            menu.innerHTML = html;

            var badge = document.getElementById('notifBadge');
            if (!badge) return;
            var tokenInput = document.querySelector('input[name="__RequestVerificationToken"]');
            if (!tokenInput) return;
            fetch('/Notifications/MarkAllRead', {
                method: 'POST',
                headers: { 'RequestVerificationToken': tokenInput.value },
                credentials: 'same-origin'
            }).then(function (r) { if (r.ok) badge.remove(); }).catch(function () { });
        })
        .catch(function () { fkNotifLoaded = false; });
}

// ===== الجهاز والمتصفح: يستخدمه شريط التثبيت وصفحة /app وبطاقة التنبيهات =====
var fkDevice = (function () {
    var ua = navigator.userAgent;
    var isIos = /iphone|ipad|ipod/i.test(ua) || (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1);
    // متصفحات داخل التطبيقات (إنستغرام، فيسبوك، تيك توك...) لا تستطيع التثبيت
    var inApp = /FBAN|FBAV|FB_IAB|Instagram|Line\/|Snapchat|musical_ly|Bytedance|TikTok|LinkedInApp|Twitter|MicroMessenger|GSA\//i.test(ua);
    var iosOtherBrowser = isIos && /CriOS|FxiOS|EdgiOS|OPiOS|OPT\/|YaBrowser|DuckDuckGo/i.test(ua);
    return {
        isIos: isIos,
        isAndroid: /android/i.test(ua),
        inApp: inApp,
        // على iPhone: Safari هو الطريق المضمون للإضافة إلى الشاشة الرئيسية
        iosSafari: isIos && !inApp && !iosOtherBrowser,
        standalone: window.matchMedia('(display-mode: standalone)').matches || window.navigator.standalone === true
    };
})();

// ===== تثبيت الموقع كتطبيق (PWA، انظر Views/Shared/_InstallPrompt.cshtml و Views/Home/App.cshtml) =====
// Chrome/Edge يطلقان beforeinstallprompt حين يكون التثبيت ممكنًا فيظهر زر تثبيت حقيقي ([data-install-native])؛
// على iPhone نعرض خطوات Safari، وفي متصفحات التطبيقات نطلب الفتح في Safari/Chrome — والشرح الكامل في /app.
// الشريط يظهر من الصفحة الثانية التي يفتحها الزائر، وإن أغلقه لا يعود قبل 30 يومًا.
(function () {
    if (fkDevice.standalone) return;
    var banner = document.getElementById('installBanner');

    var DISMISS_KEY = 'fk-install-dismissed';
    var VIEWS_KEY = 'fk-page-views';
    var deferredPrompt = null;
    var pageViews = 0;
    try {
        pageViews = (parseInt(localStorage.getItem(VIEWS_KEY), 10) || 0) + 1;
        localStorage.setItem(VIEWS_KEY, String(pageViews));
    } catch (e) { }

    function dismissedRecently() {
        try {
            var at = parseInt(localStorage.getItem(DISMISS_KEY), 10);
            return at && Date.now() - at < 30 * 24 * 60 * 60 * 1000;
        } catch (e) { return false; }
    }

    // mode: "prompt" (زر تثبيت حقيقي) / "ios" (خطوات Safari) / "ios-other" (افتح في Safari) / "inapp" (افتح في المتصفح)
    function enable(mode) {
        if (!banner || pageViews < 2 || dismissedRecently()) return;
        banner.setAttribute('data-mode', mode);
        banner.hidden = false;
    }

    window.addEventListener('beforeinstallprompt', function (e) {
        e.preventDefault();
        deferredPrompt = e;
        document.querySelectorAll('[data-install-native]').forEach(function (el) { el.hidden = false; });
        enable('prompt');
    });

    window.addEventListener('appinstalled', function () {
        deferredPrompt = null;
        if (banner) banner.hidden = true;
        document.querySelectorAll('[data-install-native]').forEach(function (el) { el.hidden = true; });
    });

    if (fkDevice.isIos) enable(fkDevice.iosSafari ? 'ios' : 'ios-other');
    else if (fkDevice.inApp) enable('inapp');

    document.addEventListener('click', function (e) {
        if (e.target.closest('[data-install-dismiss]')) {
            banner.hidden = true;
            try { localStorage.setItem(DISMISS_KEY, String(Date.now())); } catch (err) { }
            return;
        }
        if (!e.target.closest('[data-install-action]') || !deferredPrompt) return;
        e.preventDefault();
        deferredPrompt.prompt();
        deferredPrompt.userChoice.finally(function () { deferredPrompt = null; if (banner) banner.hidden = true; });
    });
})();

// ===== إشعارات الدفع: بطاقات [data-push-card] (Views/Shared/_PushCard.cshtml، Controllers/PushController.cs، الاستقبال في sw.js) =====
// الحالات: ios-install (iPhone قبل التثبيت) / off / on / denied / error / unsupported (تختفي البطاقة).
(function () {
    var cards = document.querySelectorAll('[data-push-card]');
    if (!cards.length) return;
    var tokenInput = document.querySelector('input[name="__RequestVerificationToken"]');
    var SYNC_KEY = 'fk-push-synced';

    function render(state) {
        cards.forEach(function (card) {
            card.setAttribute('data-state', state);
            // المختصرة (الرئيسية) لا تزعج من فعّل أو من حظر عمدًا؛ الكاملة في "فرصي" و/app تشرح الحالتين
            var quiet = card.getAttribute('data-variant') === 'compact' && (state === 'on' || state === 'denied');
            card.hidden = state === 'unsupported' || quiet;
        });
    }

    function post(url, body) {
        return fetch(url, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': tokenInput.value },
            credentials: 'same-origin',
            body: JSON.stringify(body)
        }).then(function (r) { if (!r.ok) throw new Error(r.status); return r.json(); });
    }

    function toBody(subscription) {
        var json = subscription.toJSON();
        return { endpoint: json.endpoint, p256dh: json.keys.p256dh, auth: json.keys.auth, tz: new Date().getTimezoneOffset() };
    }

    function keyBytes(base64url) {
        var base64 = (base64url + '==='.slice((base64url.length + 3) % 4)).replace(/-/g, '+').replace(/_/g, '/');
        var raw = atob(base64), bytes = new Uint8Array(raw.length);
        for (var i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
        return bytes;
    }

    function markSynced() {
        try { localStorage.setItem(SYNC_KEY, String(Date.now())); } catch (e) { }
    }

    function turnOn() {
        // الإذن يُطلب من نقرة المستخدم نفسها (شرط Safari على iPhone)
        return Notification.requestPermission().then(function (permission) {
            if (permission !== 'granted') { render(permission === 'denied' ? 'denied' : 'off'); return; }
            return navigator.serviceWorker.ready
                .then(function (reg) {
                    return reg.pushManager.getSubscription().then(function (sub) {
                        return sub || reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: keyBytes(cards[0].getAttribute('data-key')) });
                    });
                })
                .then(function (sub) { return post('/Push/Subscribe', toBody(sub)); })
                .then(function () { markSynced(); render('on'); });
        }).catch(function () { render('error'); });
    }

    function turnOff() {
        return navigator.serviceWorker.ready
            .then(function (reg) { return reg.pushManager.getSubscription(); })
            .then(function (sub) {
                if (!sub) return;
                var body = { endpoint: sub.endpoint };
                return sub.unsubscribe().then(function () { return post('/Push/Unsubscribe', body); });
            })
            .then(function () { render('off'); })
            .catch(function () { render('error'); });
    }

    document.addEventListener('click', function (e) {
        var btn = e.target.closest('[data-push-enable], [data-push-disable]');
        if (!btn) return;
        btn.disabled = true;
        (btn.hasAttribute('data-push-enable') ? turnOn() : turnOff()).finally(function () { btn.disabled = false; });
    });

    if (fkDevice.isIos && !fkDevice.standalone) { render('ios-install'); return; }
    if (!('serviceWorker' in navigator) || !('PushManager' in window) || !('Notification' in window) || !tokenInput) { render('unsupported'); return; }
    if (Notification.permission === 'denied') { render('denied'); return; }

    navigator.serviceWorker.ready
        .then(function (reg) { return reg.pushManager.getSubscription(); })
        .then(function (sub) {
            if (!sub || Notification.permission !== 'granted') { render('off'); return; }
            render('on');
            // مزامنة يومية صامتة: إن فقد الخادم الاشتراك أو تغيّرت اللغة/التوقيت
            var last = 0;
            try { last = parseInt(localStorage.getItem(SYNC_KEY), 10) || 0; } catch (e) { }
            if (Date.now() - last > 24 * 60 * 60 * 1000) post('/Push/Subscribe', toBody(sub)).then(markSynced).catch(function () { });
        })
        .catch(function () { render('off'); });
})();

// ===== نماذج [data-submit-once] (صفحتا الدخول): الخادم بطيء فينقر الزائر الزر مرة ثانية ويصل الطلب مرتين =====
// النموذج الذي رفضه التحقق (jQuery validate يمنع الإرسال) لا يُقفل؛ والعودة بزر الرجوع تعيد تفعيل الزر.
document.addEventListener('submit', function (e) {
    var form = e.target;
    if (e.defaultPrevented || !form.hasAttribute('data-submit-once')) return;
    if (form.dataset.submitting) { e.preventDefault(); return; }
    form.dataset.submitting = '1';
    // الزر المعطَّل لا يُرسل اسمه وقيمته (مثل Publish=true في «حفظ ونشر»)؛ فننسخهما إلى حقل مخفي قبل التعطيل
    var submitter = e.submitter;
    if (submitter && submitter.name) {
        var carry = document.createElement('input');
        carry.type = 'hidden';
        carry.name = submitter.name;
        carry.value = submitter.value;
        carry.setAttribute('data-submitter-carry', '');
        form.appendChild(carry);
    }
    // حالة تحميل مرئية ومعلَنة (3.5): الزر يتعطل ويظهر عليه مؤشر دوران
    form.querySelectorAll('[type="submit"]').forEach(function (b) { b.disabled = true; b.setAttribute('aria-busy', 'true'); b.classList.add('is-loading'); });
});
window.addEventListener('pageshow', function () {
    document.querySelectorAll('form[data-submit-once]').forEach(function (form) {
        delete form.dataset.submitting;
        form.querySelectorAll('[data-submitter-carry]').forEach(function (i) { i.remove(); });
        form.querySelectorAll('[type="submit"]').forEach(function (b) { b.disabled = false; b.removeAttribute('aria-busy'); b.classList.remove('is-loading'); });
    });
});

// ===== «دول الفرصة» (Views/Opportunity/_CountryCheckboxes): «كل دول العالم» يحدّد كل الدول، و«الوطن العربي» كل الدول العربية =====
// إلغاء دولة يلغي الاختيار الشامل الذي يضمّها، وتحديد كل الدول العربية يدويًا يحدّد «الوطن العربي».
// الاستماع في طور الالتقاط ليُكمل التحديد قبل مستمعي الصفحة (زر الحفظ في Create يقرأ المربعات المحددة).
(function () {
    function boxes(picker, region) {
        return [].slice.call(picker.querySelectorAll(region ? 'input[data-region="' + region + '"]' : 'input[data-region]'));
    }
    function set(list, value) { list.forEach(function (b) { b.checked = value; }); }
    function expand(picker) {
        if (boxes(picker, 'world').some(function (b) { return b.checked; })) set(boxes(picker), true);
        else if (boxes(picker, 'arab-world').some(function (b) { return b.checked; })) set(boxes(picker, 'arab'), true);
    }
    document.addEventListener('change', function (e) {
        var box = e.target;
        var picker = box && box.closest && box.closest('[data-country-picker]');
        if (!picker || !box.dataset.region) return;
        var region = box.dataset.region;
        if (region === 'world') { set(boxes(picker), box.checked); return; }
        if (region === 'arab-world') {
            set(boxes(picker, 'arab'), box.checked);
            if (!box.checked) set(boxes(picker, 'world'), false);
            return;
        }
        if (!box.checked) {
            set(boxes(picker, 'world'), false);
            if (region === 'arab') set(boxes(picker, 'arab-world'), false);
        } else if (region === 'arab' && boxes(picker, 'arab').every(function (b) { return b.checked; })) {
            set(boxes(picker, 'arab-world'), true);
        }
    }, true);
    // فرصة قديمة محفوظة بـ«كل دول العالم» أو «الوطن العربي» وحده: تظهر دولها محددة عند فتح التعديل
    document.querySelectorAll('[data-country-picker]').forEach(expand);
})();

// ===== قائمة الهاتف: تُغلق عند النقر خارجها (الروابط تغلقها بـ data-close-menu أعلاه) =====
document.addEventListener('click', function (e) {
    var nav = document.getElementById('navContent');
    if (!nav || !nav.classList.contains('show')) return;
    if (e.target.closest('#navContent') || e.target.closest('.mobile-menu-btn')) return;
    nav.classList.remove('show');
});


// ===== «تابع هذه المنظمة» (3.2): إرسال بـfetch وتبديل الزر دون إعادة تحميل؛ بلا JS يُرسل النموذج عاديًا =====
document.addEventListener('submit', function (e) {
    var form = e.target.closest ? e.target.closest('[data-follow-form]') : null;
    if (!form || !window.fetch || !window.FormData) return;
    e.preventDefault();
    var btn = form.querySelector('button');
    if (!btn || btn.disabled) return;
    btn.disabled = true;
    fetch(form.action, { method: 'POST', body: new FormData(form), credentials: 'same-origin', headers: { 'Accept': 'application/json', 'X-Requested-With': 'XMLHttpRequest' } })
        .then(function (r) { return r.ok ? r.json() : Promise.reject(r.status); })
        .then(function (j) {
            btn.classList.toggle('is-following', !!j.following);
            btn.setAttribute('aria-pressed', j.following ? 'true' : 'false');
            var icon = btn.querySelector('i'); if (icon) icon.className = 'bi ' + (j.following ? 'bi-bell-fill' : 'bi-bell');
            var label = btn.querySelector('span'); if (label) label.textContent = btn.getAttribute(j.following ? 'data-text-following' : 'data-text-follow');
            document.querySelectorAll('[data-follower-count]').forEach(function (c) { if (typeof j.count === 'number') c.textContent = j.count; });
            btn.disabled = false;
        })
        .catch(function () { btn.disabled = false; form.submit(); });
});
