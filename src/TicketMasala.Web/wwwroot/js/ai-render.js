// Renders model-generated text as HTML, safely.
//
// AI-01: `marked` removed its `sanitize` option in v5, so the parser is not a
// sanitizer and `marked.parse(x, { sanitize: true })` passes HTML straight
// through. Model output is derived from untrusted ticket prose (inbound email,
// citizen submissions), so it must never reach innerHTML unsanitized.
//
// Every AI-generated response goes through window.renderAiMarkdown. If either
// library is missing, the text is escaped rather than rendered.
(function () {
    'use strict';

    function escapeText(value) {
        var div = document.createElement('div');
        div.textContent = value;
        return div.innerHTML;
    }

    window.renderAiMarkdown = function (text) {
        if (text === null || text === undefined || text === '') return '';
        var source = String(text);

        if (typeof window.marked === 'undefined' || typeof window.marked.parse !== 'function') {
            return escapeText(source);
        }
        if (typeof window.DOMPurify === 'undefined') {
            return escapeText(source);
        }

        var html;
        try {
            html = window.marked.parse(source);
        } catch (e) {
            return escapeText(source);
        }

        // DOMPurify returns a TrustedHTML object under a Trusted Types policy;
        // innerHTML accepts it, but String() keeps this usable in both modes.
        return String(window.DOMPurify.sanitize(html, { USE_PROFILES: { html: true } }));
    };
})();
