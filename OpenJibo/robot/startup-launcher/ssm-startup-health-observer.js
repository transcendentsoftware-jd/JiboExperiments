'use strict';

var posix = require('path').posix;
// Call from trusted SSM main-process code before or just after the first
// navigation commits. Pass awaitNavigation for a fresh, unnavigated window.
function observe(options, callback, skillOnly) {
    var expected = options.expected;
    var directory = expected.loadedDirectory;
    if (typeof directory !== 'string' || directory === '/' || posix.resolve(directory) !== directory ||
        expected.skillName !== 'openjibo-startup' || expected.version !== '0.3.1' ||
        typeof expected.bootId !== 'string' || !expected.bootId ||
        typeof options.timeoutMs !== 'number' || options.timeoutMs % 1 !== 0 ||
        options.timeoutMs < 1 || options.timeoutMs > 30000) {
        throw new TypeError('Expected one bounded Startup candidate observation');
    }
    var expectedUrl = 'file://' + directory.split('/').map(encodeURIComponent).join('/') + '/index.html';
    var waiting = skillOnly ? null : options.getWaitingWindow();
    var candidate = options.getSkillWindow();
    var contents = candidate && candidate.webContents;
    var stopped = false;
    var reported = false;
    var subscribed = false;
    var acknowledged = false;
    var awaitingCommit = options.awaitNavigation === true;
    var loadingStarted = false;
    var deadline;
    var poll;
    var events = {
        'did-start-loading': startedLoading,
        'did-navigate': committed,
        'did-navigate-in-page': invalidate,
        'did-fail-load': invalidate,
        crashed: invalidate,
        destroyed: invalidate
    };

    function currentWindows() {
        return candidate && contents && options.getSkillWindow() === candidate &&
            candidate.webContents === contents &&
            (skillOnly || (waiting && candidate !== waiting && options.getWaitingWindow() === waiting &&
                !(waiting.isDestroyed && waiting.isDestroyed()))) &&
            !(candidate.isDestroyed && candidate.isDestroyed()) &&
            !(contents.isDestroyed && contents.isDestroyed()) && !contents.isCrashed();
    }

    function cancel() {
        if (stopped) return;
        stopped = true;
        clearTimeout(deadline);
        clearTimeout(poll);
        if (!subscribed) return;
        options.ipcMain.removeListener('init-done', acknowledge);
        Object.keys(events).forEach(function (event) { contents.removeListener(event, events[event]); });
    }

    function finish(value) {
        if (stopped) return;
        cancel();
        if (!reported) callback(value);
    }

    function invalidate() { finish(null); }

    function startedLoading() {
        if (!awaitingCommit || loadingStarted) { invalidate(); return; }
        loadingStarted = true;
    }

    function committed(_event, url) {
        if (!awaitingCommit || !loadingStarted || url !== expectedUrl || !stillCurrent()) { invalidate(); return; }
        awaitingCommit = false;
    }

    function stillCurrent() {
        try { return currentWindows() && contents.getURL() === expectedUrl; }
        catch (_) { return false; }
    }

    function canSubscribe() {
        if (!awaitingCommit) return stillCurrent();
        try { return currentWindows() && ['', 'about:blank'].indexOf(contents.getURL()) !== -1; }
        catch (_) { return false; }
    }

    function isSkillVisible() {
        return !contents.isLoadingMainFrame() && candidate.isVisible() === true;
    }

    function isReportCurrent() {
        try { return !stopped && reported && stillCurrent() && isSkillVisible(); }
        catch (_) { return false; }
    }

    function sampleVisibility() {
        if (stopped) return;
        if (!stillCurrent()) { invalidate(); return; }
        var visible;
        try {
            visible = isSkillVisible() && (skillOnly || waiting.isVisible() === false);
        }
        catch (_) { invalidate(); return; }
        if (visible) {
            var report = {
                bootId: expected.bootId,
                skillName: expected.skillName,
                version: expected.version,
                loadedDirectory: directory,
                initDone: true,
                rendererVisible: true
            };
            if (skillOnly) {
                // Keep navigation listeners and deadline until the coordinator
                // finishes so a reload invalidates a report already delivered.
                reported = true;
                report.isCurrent = isReportCurrent;
                callback(report);
            } else {
                report.waitingScreenHidden = true;
                finish(report);
            }
        } else {
            poll = setTimeout(sampleVisibility, 25);
        }
    }

    function acknowledge(event) {
        if (!event || event.sender !== contents || awaitingCommit || acknowledged) return;
        if (!stillCurrent()) { invalidate(); return; }
        acknowledged = true;
        // Give the stock init-done listener its turn before reading visibility.
        poll = setTimeout(sampleVisibility, 0);
    }

    if (!canSubscribe()) {
        invalidate();
        return cancel;
    }
    Object.keys(events).forEach(function (event) { contents.on(event, events[event]); });
    options.ipcMain.on('init-done', acknowledge);
    subscribed = true;
    deadline = setTimeout(invalidate, options.timeoutMs);
    return cancel;
}

module.exports = {
    observeStartupHealth: function (options, callback) { return observe(options, callback, false); },
    observeStartupSkill: function (options, callback) { return observe(options, callback, true); }
};
