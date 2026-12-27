'use strict';

var posix = require('path').posix;
var randomBytes = require('crypto').randomBytes;
// Call from trusted SSM main-process code before or just after the first
// navigation commits. Pass awaitNavigation for a fresh, unnavigated window.
function observe(options, callback, skillOnly) {
    var expected = options.expected;
    var bootId = expected.bootId;
    var launchId = expected.launchId;
    var directory = expected.loadedDirectory;
    if (typeof directory !== 'string' || directory === '/' || posix.resolve(directory) !== directory ||
        expected.skillName !== 'openjibo-startup' || expected.version !== '0.3.1' ||
        typeof bootId !== 'string' || !bootId || typeof launchId !== 'string' || !launchId ||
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
    var pidChannel = options.onRendererPid && 'openjibo-startup-renderer-pid-' + randomBytes(16).toString('hex');
    var pidRequested = false;
    var awaitingCommit = options.awaitNavigation === true;
    var loadingStarted = false;
    var deadline;
    var poll;
    var events = {
        'did-start-loading': startedLoading,
        'did-navigate': committed,
        'did-finish-load': requestRendererPid,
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
        if (pidChannel) options.ipcMain.removeListener(pidChannel, receiveRendererPid);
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

    function requestRendererPid() {
        if (!pidChannel || pidRequested || stopped || awaitingCommit || !stillCurrent()) return;
        pidRequested = true;
        try { contents.send('openjibo-startup-renderer-identity', pidChannel, expectedUrl); }
        catch (_) { invalidate(); }
    }

    function receiveRendererPid(event, pid) {
        if (stopped || !pidRequested || !event || event.sender !== contents || !stillCurrent() ||
            !Number.isInteger(pid) || pid < 1 || pid > 0x7fffffff) return;
        options.ipcMain.removeListener(pidChannel, receiveRendererPid);
        options.onRendererPid(pid);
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
                bootId: bootId,
                launchId: launchId,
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
        requestRendererPid();
        if (stopped) return;
        // Give the stock init-done listener its turn before reading visibility.
        poll = setTimeout(sampleVisibility, 0);
    }

    if (!canSubscribe()) {
        invalidate();
        return cancel;
    }
    Object.keys(events).forEach(function (event) { contents.on(event, events[event]); });
    options.ipcMain.on('init-done', acknowledge);
    if (pidChannel) options.ipcMain.on(pidChannel, receiveRendererPid);
    subscribed = true;
    deadline = setTimeout(invalidate, options.timeoutMs);
    return cancel;
}

// Arm in the waiting window's owning process before dispatching the launch.
function observeStartupWaiting(options, callback) {
    var bootId = options.expected.bootId;
    var launchId = options.expected.launchId;
    var timeout = options.timeoutMs;
    if (typeof bootId !== 'string' || !bootId || typeof launchId !== 'string' || !launchId ||
        typeof timeout !== 'number' ||
        timeout % 1 !== 0 || timeout < 1 || timeout > 30000) {
        throw new TypeError('Expected one bounded Startup waiting-window observation');
    }
    var waiting = options.getWaitingWindow();
    var documentUrl = options.waitingDocumentUrl;
    var contents = documentUrl && waiting && waiting.webContents;
    var documentEvents = ['did-start-loading', 'did-navigate', 'did-navigate-in-page',
        'did-fail-load', 'crashed', 'destroyed'];
    var stopped = false;
    var subscribed = false;
    var reported = false;
    var deadline;

    function matchesVisibility(visible) {
        try {
            return !stopped && waiting && options.getWaitingWindow() === waiting &&
                !(waiting.isDestroyed && waiting.isDestroyed()) && waiting.isVisible() === visible &&
                (!documentUrl || (contents && waiting.webContents === contents &&
                    !(contents.isDestroyed && contents.isDestroyed()) && !contents.isCrashed() &&
                    !contents.isLoadingMainFrame() && contents.getURL() === documentUrl));
        } catch (_) { return false; }
    }

    function cancel() {
        if (stopped) return;
        stopped = true;
        clearTimeout(deadline);
        if (!subscribed) return;
        waiting.removeListener('hide', hidden);
        waiting.removeListener('show', invalidate);
        waiting.removeListener('closed', invalidate);
        if (contents) documentEvents.forEach(function (event) { contents.removeListener(event, invalidate); });
    }

    function invalidate() {
        if (stopped) return;
        cancel();
        if (!reported) callback(null);
    }

    function hidden() {
        if (!matchesVisibility(false)) { invalidate(); return; }
        if (reported) return;
        reported = true;
        callback({ bootId: bootId, launchId: launchId, waitingScreenHidden: true,
            isCurrent: function () { return matchesVisibility(false) === true; } });
    }

    if (!matchesVisibility(true)) {
        invalidate();
        return cancel;
    }
    waiting.on('hide', hidden);
    waiting.on('show', invalidate);
    waiting.on('closed', invalidate);
    if (contents) documentEvents.forEach(function (event) { contents.on(event, invalidate); });
    subscribed = true;
    deadline = setTimeout(invalidate, timeout);
    return cancel;
}

// Arm in the stock waiting window's owner while the candidate is visible.
// The owner supplies the reviewed document URL and current system boot ID.
function observeRestoredStartupWaiting(options, callback) {
    var expected = options.expected;
    var bootId = expected.bootId;
    var launchId = expected.launchId;
    var systemBootId = expected.systemBootId;
    var documentUrl = options.waitingDocumentUrl;
    var timeout = options.timeoutMs;
    if (typeof bootId !== 'string' || !bootId || typeof launchId !== 'string' || !launchId ||
        typeof systemBootId !== 'string' || !systemBootId || typeof documentUrl !== 'string' ||
        !/^file:\/\/\/.+/.test(documentUrl) || typeof timeout !== 'number' ||
        timeout % 1 !== 0 || timeout < 1 || timeout > 30000) {
        throw new TypeError('Expected one bounded Startup waiting-window restoration observation');
    }

    var waiting = options.getWaitingWindow();
    var contents = waiting && waiting.webContents;
    var stopped = false;
    var subscribed = false;
    var reported = false;
    var deadline;
    var invalidWindowEvents = ['hide', 'closed', 'minimize', 'unresponsive'];
    var invalidContentEvents = ['did-start-loading', 'did-navigate', 'did-navigate-in-page',
        'did-fail-load', 'crashed', 'destroyed'];

    function matches(visible) {
        try {
            return !stopped && waiting && contents && options.getWaitingWindow() === waiting &&
                waiting.webContents === contents && !(waiting.isDestroyed && waiting.isDestroyed()) &&
                !(waiting.isMinimized && waiting.isMinimized()) &&
                !(contents.isDestroyed && contents.isDestroyed()) && !contents.isCrashed() &&
                !contents.isLoadingMainFrame() && contents.getURL() === documentUrl &&
                waiting.isVisible() === visible;
        } catch (_) { return false; }
    }

    function cancel() {
        if (stopped) return;
        stopped = true;
        clearTimeout(deadline);
        if (!subscribed) return;
        waiting.removeListener('show', shown);
        invalidWindowEvents.forEach(function (event) { waiting.removeListener(event, invalidate); });
        invalidContentEvents.forEach(function (event) { contents.removeListener(event, invalidate); });
    }

    function invalidate() {
        if (stopped) return;
        cancel();
        if (!reported) callback(null);
    }

    function isCurrent() {
        if (reported && matches(true)) return true;
        invalidate();
        return false;
    }

    function shown() {
        if (!matches(true)) { invalidate(); return; }
        if (reported) return;
        reported = true;
        callback({ bootId: bootId, launchId: launchId, systemBootId: systemBootId,
            waitingScreenVisible: true, isCurrent: isCurrent });
    }

    var wasVisible = (options.allowInitiallyVisible === true && bootId === systemBootId ||
        options.allowPreviouslyShown === true) && matches(true);
    if (!wasVisible && !matches(false)) {
        invalidate();
        return cancel;
    }
    waiting.on('show', shown);
    invalidWindowEvents.forEach(function (event) { waiting.on(event, invalidate); });
    invalidContentEvents.forEach(function (event) { contents.on(event, invalidate); });
    subscribed = true;
    deadline = setTimeout(invalidate, timeout);
    if (wasVisible) shown();
    return cancel;
}

module.exports = {
    observeStartupHealth: function (options, callback) { return observe(options, callback, false); },
    observeStartupSkill: function (options, callback) { return observe(options, callback, true); },
    observeStartupWaiting: observeStartupWaiting,
    observeRestoredStartupWaiting: observeRestoredStartupWaiting
};
