import { execFileSync } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { closeSync, fsyncSync, lstatSync, openSync, readFileSync, renameSync, unlinkSync,
    writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { performance } from 'node:perf_hooks';
import { fileURLToPath } from 'node:url';

const materializer = fileURLToPath(new URL('./materialize-startup-ota-lab.py', import.meta.url));
const installedFilesMismatch = 3;

function publishSelection(root, receipt) {
    const selection = join(root, 'selected.json');
    const encoded = Buffer.from(
        `{"packageSha256": "${receipt.packageSha256}", "relativeDirectory": "${receipt.relativeDirectory}", "version": "${receipt.version}"}
`
    );
    const previous = lstatSync(selection, { throwIfNoEntry: false });
    if (previous) {
        if (!previous.isFile() || previous.nlink !== 1 || previous.size > 4096) {
            throw new Error('Unexpected Startup selection file.');
        }
        if (readFileSync(selection).equals(encoded)) return;
    }

    const temporary = join(root, `.selection-${randomUUID()}`);
    const fd = openSync(temporary, 'wx', 0o600);
    let published = false;
    try {
        try {
            writeFileSync(fd, encoded);
            fsyncSync(fd);
        } finally {
            closeSync(fd);
        }
        renameSync(temporary, selection);
        published = true;
        if (process.platform !== 'win32') {
            const directory = openSync(root, 'r');
            try {
                fsyncSync(directory);
            } finally {
                closeSync(directory);
            }
        }
    } finally {
        if (!published) unlinkSync(temporary);
    }
}

// Run one boot coordinator per detached lab directory. The SQLite store
// records the attempt before the coordinator publishes the skill files.
export function startupLabInstaller({ store, root, python = process.platform === 'win32' ? 'python' : 'python3' }) {
    function materialize(action) {
        const { bytes, version } = store.selectedPackage();
        const receipt = JSON.parse(execFileSync(python, ['-B', materializer, action, root, version], {
            input: bytes, encoding: 'utf8', timeout: 15_000, maxBuffer: 64_000,
            stdio: ['pipe', 'pipe', 'pipe']
        }));
        if (action === 'prepare') {
            const digest = createHash('sha256').update(bytes).digest('hex');
            if (receipt.version !== version || receipt.packageSha256 !== digest ||
                receipt.relativeDirectory !== `releases/${digest}`) {
                throw new Error('Startup preparation receipt differs from the selected package.');
            }
            // The subprocess prepares immutable files. Only this process can
            // publish the selection, while the store holds the trust check.
            store.withSelectedPackage((current) => {
                if (current.version !== version || !current.bytes.equals(bytes)) {
                    throw new Error('Startup package selection changed during preparation.');
                }
                publishSelection(root, receipt);
            });
        }
        return receipt;
    }

    return {
        beginBoot(conditions) {
            const boot = store.beginBoot(conditions);
            try {
                return { ...boot, installation: materialize('prepare') };
            } catch (error) {
                if (boot.reason === 'confirmed-release' && error.status === installedFilesMismatch) {
                    const restored = store.restoreBaseline();
                    return { trialStarted: false, reason: 'confirmed-installation-mismatch', ...restored,
                        installation: materialize('prepare') };
                }
                if (!boot.trialStarted) throw error;
                store.finishBoot(boot.bootId, false);
                return { trialStarted: false, reason: 'candidate-install-failed', installation: materialize('prepare') };
            }
        },

        finishBoot(bootId, healthy) {
            if (healthy === true) {
                try {
                    materialize('verify');
                } catch {
                    const restored = store.finishBoot(bootId, false);
                    if (!restored.baselineRestored) return restored;
                    return { accepted: false, reason: 'installation-mismatch', baselineRestored: true,
                        installation: materialize('prepare') };
                }
            }
            const result = store.finishBoot(bootId, healthy);
            return result.baselineRestored ? { ...result, installation: materialize('prepare') } : result;
        },

        restoreBaseline() {
            const result = store.restoreBaseline();
            return { ...result, installation: materialize('prepare') };
        },

        withdrawStagedOffer() {
            const result = store.withdrawStagedOffer();
            return result.baselineRestored ? { ...result, installation: materialize('prepare') } : result;
        }
    };
}

// Each adapter reports from its own display owner. Its isCurrent check must
// revalidate the observed window and document when both reports have arrived.
export function observeStartupDisplays({ observeSkill, observeWaiting }) {
    if (typeof observeSkill !== 'function' || typeof observeWaiting !== 'function') {
        throw new TypeError('Both Startup display observers are required.');
    }
    return async (expected, signal) => {
        const [skill, waiting] = await Promise.all([
            Promise.resolve().then(() => observeSkill(expected, signal)),
            Promise.resolve().then(() => observeWaiting(expected, signal))
        ]);
        if (signal.aborted || typeof expected.launchId !== 'string' || !expected.launchId ||
            skill?.bootId !== expected.bootId || waiting?.bootId !== expected.bootId ||
            skill.launchId !== expected.launchId || waiting.launchId !== expected.launchId ||
            skill.skillName !== expected.skillName || skill.version !== expected.version ||
            skill.loadedDirectory !== expected.loadedDirectory || skill.initDone !== true ||
            skill.rendererVisible !== true || waiting.waitingScreenHidden !== true ||
            typeof skill.isCurrent !== 'function' || typeof waiting.isCurrent !== 'function') {
            return null;
        }
        const [skillCurrent, waitingCurrent] = await Promise.all([
            Promise.resolve().then(() => skill.isCurrent(signal)),
            Promise.resolve().then(() => waiting.isCurrent(signal))
        ]);
        if (signal.aborted || skillCurrent !== true || waitingCurrent !== true) {
            return null;
        }
        return { ...expected, initDone: true, rendererVisible: true, waitingScreenHidden: true };
    };
}

// observe is a trusted host adapter, not data from the installed renderer.
export async function runStartupLabBoot({ installer, root, conditions, observe, timeoutMs = 5000 }) {
    if (typeof observe !== 'function' || !Number.isInteger(timeoutMs) || timeoutMs < 1 || timeoutMs > 30_000) {
        throw new TypeError('A bounded Startup health observer is required.');
    }
    const boot = installer.beginBoot(conditions);
    if (!boot.trialStarted) return boot;

    const expected = Object.freeze({
        bootId: boot.bootId,
        launchId: randomUUID(),
        skillName: 'openjibo-startup',
        version: boot.installation.version,
        loadedDirectory: join(root, boot.installation.relativeDirectory)
    });
    const controller = new AbortController();
    const timeout = Symbol('timeout');
    const deadline = performance.now() + timeoutMs;
    let observation;
    let timer;
    try {
        observation = await Promise.race([
            Promise.resolve().then(() => observe(expected, controller.signal)),
            new Promise((resolve) => { timer = setTimeout(() => resolve(timeout), timeoutMs); })
        ]);
    } catch {
        observation = null;
    } finally {
        clearTimeout(timer);
    }
    // A synchronous observer can overrun the deadline before the timer gets a turn.
    if (performance.now() >= deadline) observation = timeout;
    const healthy = observation?.bootId === expected.bootId && observation.launchId === expected.launchId &&
        observation.skillName === expected.skillName && observation.version === expected.version &&
        observation.loadedDirectory === expected.loadedDirectory && observation.initDone === true &&
        observation.rendererVisible === true && observation.waitingScreenHidden === true;
    if (!healthy) {
        controller.abort();
        const result = installer.finishBoot(boot.bootId, false);
        return { ...result, bootVerified: false,
            reason: observation === timeout ? 'health-timeout' : 'health-observation-mismatch' };
    }
    try {
        const result = installer.finishBoot(boot.bootId, true);
        return { ...result, bootVerified: result.accepted };
    } finally {
        controller.abort();
    }
}
