/* الدخول بحساب Google من الصفحة نفسها: زر Google الرسمي (data-button، صفحات الدخول والتسجيل)
   أو بطاقة الضغطة الواحدة (One Tap، صفحات المحتوى؛ تُحمَّل بعد اكتمال الصفحة حتى لا تبطئها). */
(function () {
    var me = document.currentScript;
    if (!me || !me.dataset.client || !window.fetch) return;
    var slot = me.dataset.button && document.getElementById(me.dataset.button);
    var note = document.getElementById('gsi-note'), failed = document.getElementById('gsi-failed');
    var hint = note && note.textContent;

    function busy(on) {
        if (!slot) return;
        slot.style.pointerEvents = on ? 'none' : '';
        slot.style.opacity = on ? '.5' : '';
        if (note) note.textContent = on ? note.dataset.busy : hint;
        if (failed && on) failed.hidden = true;
    }
    function fail() {
        busy(false);
        if (slot && failed) failed.hidden = false;
    }

    function signIn(answer) {
        var body = new FormData();
        body.append('credential', answer.credential);
        if (slot) {
            body.append('button', 'true');
            if (me.dataset.return) body.append('returnUrl', me.dataset.return);
        }
        busy(true);
        // X-Requested-With: ترويسة لا يستطيع موقع آخر إرسالها إلينا (بديل رمز CSRF في صفحات الزائر)
        fetch(me.dataset.url, { method: 'POST', body: body, credentials: 'same-origin', headers: { 'X-Requested-With': 'fetch', 'Accept': 'application/json' } })
            .then(function (r) { return r.json(); })
            .then(function (j) {
                if (j.redirect) location.assign(j.redirect);
                else if (j.ok) location.reload(); // البطاقة: الصفحة نفسها بأزرار العضو
                else fail();
            })
            .catch(fail);
    }

    // حُجب سكربت Google أو لم يصل: لا زر فارغًا ولا «أو»، ويبقى البريد وكلمة المرور
    function noGoogle() {
        var box = document.getElementById('gsi-live');
        if (slot && box) box.hidden = true;
    }

    function start() {
        var s = document.createElement('script');
        s.src = 'https://accounts.google.com/gsi/client';
        s.async = true;
        s.onerror = noGoogle;
        s.onload = function () {
            if (!window.google || !google.accounts) return noGoogle();
            var options = { client_id: me.dataset.client, callback: signIn, context: slot ? 'use' : 'signup', auto_select: false, itp_support: true };
            if (!slot) {
                options.cancel_on_tap_outside = false;
                options.use_fedcm_for_prompt = true;
            }
            google.accounts.id.initialize(options);
            if (!slot) return google.accounts.id.prompt();
            google.accounts.id.renderButton(slot, {
                type: 'standard', theme: 'outline', size: 'large', text: 'continue_with', shape: 'rectangular', logo_alignment: 'center',
                width: Math.max(200, Math.min(400, slot.parentNode.clientWidth)), locale: me.dataset.lang
            });
        };
        document.head.appendChild(s);
    }

    if (slot) return start();
    function later() { setTimeout(start, 1500); }
    if (document.readyState === 'complete') later(); else window.addEventListener('load', later);
})();
