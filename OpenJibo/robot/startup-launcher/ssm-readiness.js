'use strict';

var stockStartupPage = 'file:///usr/local/bin/jibo-ssm/index.html';
function isStartupDocumentReady(document, expectedPage) {
    function hasClass(element, token) {
        return element && typeof element.className === 'string' &&
            element.className.split(/\s+/).indexOf(token) !== -1;
    }
    if (!document || document.URL !== expectedPage) return false;
    var screen = document.getElementById('view-screen');
    var content = document.getElementById('view-content');
    var message = document.getElementById('view-message');
    return !!(hasClass(screen, 'mode-int-developer') && !hasClass(screen, 'mode-empty') &&
        hasClass(content, 'status-success') && !hasClass(content, 'status-loading') &&
        !hasClass(content, 'status-error') && message &&
        typeof message.textContent === 'string' && message.textContent.trim() === 'Waiting for skill to begin...');
}

// The caller supplies the current document from a trusted SSM renderer observer.
function createSsmReadiness(getDocument) {
    if (typeof getDocument !== 'function') throw new TypeError('A live SSM document reader is required');
    return function isSsmReady() {
        return isStartupDocumentReady(getDocument(), stockStartupPage);
    };
}

module.exports = {
    createSsmReadiness: createSsmReadiness,
    stockStartupPage: stockStartupPage,
    rendererQuery: '(' + isStartupDocumentReady.toString() + ')(document,' + JSON.stringify(stockStartupPage) + ')',
};
