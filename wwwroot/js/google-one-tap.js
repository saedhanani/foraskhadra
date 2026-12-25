/* بطاقة Google بضغطة واحدة (One Tap): تُحمَّل بعد اكتمال الصفحة حتى لا تبطئها. */
(function () {
    var me = document.currentScript;
    if (!me || !me.dataset.client || !window.fetch) return;

    function signIn(answer) {
        var body = new FormData();
        body.append('credential', answer.credential);
        // X-Requested-With: ترويسة لا يستطيع موقع آخر إرسالها إلينا (بديل رمز CSRF في صفحات الزائر)
        fetch(me.dataset.url, { method: 'POST', body: body, credentials: 'same-origin', headers: { 'X-Requested-With': 'fetch', 'Accept': 'application/json' } })
            .then(function (r) { return r.json(); })
            .then(function (j) {
                if (j.ok) location.reload(); // الصفحة نفسها بأزرار العضو
                else if (j.redirect) location.assign(j.redirect);
            })
            .catch(function () { });
    }

    function start() {
        var s = document.createElement('script');
        s.src = 'https://accounts.google.com/gsi/client';
        s.async = true;
        s.onload = function () {
            if (!window.google || !google.accounts) return;
            google.accounts.id.initialize({
                client_id: me.dataset.client, callback: signIn, context: 'signup',
                auto_select: false, cancel_on_tap_outside: false, itp_support: true, use_fedcm_for_prompt: true
            });
            google.accounts.id.prompt();
        };
        document.head.appendChild(s);
    }

    function later() { setTimeout(start, 1500); }
    if (document.readyState === 'complete') later(); else window.addEventListener('load', later);
})();
