'use strict';

var readiness = require('./ssm-readiness');
var invalidations = ['did-start-loading', 'did-navigate', 'did-fail-load', 'crashed', 'destroyed'];

// This adapter receives the specific BrowserWindow held by the trusted SSM main process.
function createSsmRendererObserver(getWindow) {
    if (typeof getWindow !== 'function') throw new TypeError('An SSM window reader is required');
    return function observeSsmReady(callback) {
        var window = getWindow();
        var contents = window && window.webContents;
        var finished = false;
        var subscribed = [];

        function isCurrent() {
            return contents && getWindow() === window && window.webContents === contents &&
                !(contents.isDestroyed && contents.isDestroyed()) && !contents.isCrashed() &&
                !contents.isLoadingMainFrame() && contents.getURL() === readiness.stockStartupPage;
        }

        function cancel() {
            if (finished) return;
            finished = true;
            subscribed.forEach(function (event) { contents.removeListener(event, invalidated); });
        }

        function finish(error, ready) {
            if (finished) return;
            cancel();
            callback(error, ready);
        }

        function invalidated() { finish(null, false); }

        if (!isCurrent()) {
            finish(null, false);
            return cancel;
        }
        invalidations.forEach(function (event) {
            contents.on(event, invalidated);
            subscribed.push(event);
        });
        try {
            // Electron 1.0.1 uses a result callback, without a simulated user gesture.
            contents.executeJavaScript(readiness.rendererQuery, false, function (result) {
                if (finished) return;
                var ready = false;
                var error = null;
                try { ready = result === true && isCurrent(); }
                catch (failure) { error = failure; }
                finish(error, ready);
            });
        } catch (error) {
            if (finished) throw error;
            finish(error, false);
        }
        return cancel;
    };
}

module.exports = { createSsmRendererObserver: createSsmRendererObserver };
