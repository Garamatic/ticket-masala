/*
 * CSP (T-38): inline event attributes cannot carry a nonce, so a policy without
 * 'unsafe-inline' blocks them. The views therefore declare intent as data
 * attributes and this file dispatches it to a handler the page registers.
 *
 * Before: <button onclick="retrainModel(this)">
 * After:  <button data-csp-click="retrainModel">
 *         window.cspHandlers.retrainModel = function (el) { ... }
 *
 * Verbs that used to be inline one-liners (`location.reload()`,
 * `window.history.back()`, a redirect, opening another port) are implemented
 * here so no page needs to redefine them.
 */
(function () {
    'use strict';

    window.cspHandlers = window.cspHandlers || {};

    function run(name, el, event) {
        var handler = window.cspHandlers[name];
        if (typeof handler !== 'function') {
            // Say so loudly: a button that silently does nothing is worse than
            // the console error a developer will read.
            console.error('csp: no handler registered for "' + name + '"');
            return false;
        }
        handler(el, event);
        return true;
    }

    document.addEventListener('click', function (event) {
        var el = event.target.closest('[data-csp-click]');
        if (!el) return;
        // Elements that used to be anchors with href="#" relied on the inline
        // handler returning false; keep that behaviour for any data-csp-click.
        if (el.getAttribute('href') === '#') event.preventDefault();
        run(el.getAttribute('data-csp-click'), el, event);
    });

    document.addEventListener('change', function (event) {
        var el = event.target.closest('[data-csp-change]');
        if (el) run(el.getAttribute('data-csp-change'), el, event);
    });

    document.addEventListener('submit', function (event) {
        var form = event.target.closest('[data-csp-confirm]');
        if (!form) return;
        if (!window.confirm(form.getAttribute('data-csp-confirm'))) {
            event.preventDefault();
        }
    });

    // htmx evaluates `hx-on:` attributes with Function(), which is exactly what
    // dropping 'unsafe-eval' forbids. The one form that used it declares
    // data-reset-on-success instead, and this listener performs the reset.
    document.body.addEventListener('htmx:afterRequest', function (event) {
        var el = event.detail && event.detail.elt;
        if (!el || !el.hasAttribute || !el.hasAttribute('data-reset-on-success')) return;
        if (event.detail.successful && typeof el.reset === 'function') el.reset();
    });

    // Shared verbs.
    window.cspHandlers.reload = function () {
        window.location.reload();
    };
    window.cspHandlers.back = function () {
        window.history.back();
    };
    window.cspHandlers.navigate = function (el) {
        window.location.href = el.getAttribute('data-href');
    };
    window.cspHandlers.launchTenant = function (el) {
        var path = el.getAttribute('data-path') || '/';
        var url = window.location.protocol + '//' + window.location.hostname +
            ':' + el.getAttribute('data-port') + path;
        window.open(url, '_blank');
    };
})();
