import { readFile, readlink } from 'node:fs/promises';
import { setTimeout as delay } from 'node:timers/promises';

const identity = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/u;
const bootIdPath = '/proc/sys/kernel/random/boot_id';

async function systemBootId() {
    const boot = (await readFile(bootIdPath, 'utf8')).trim();
    if (!identity.test(boot) || await readlink('/proc/self') !== String(process.pid)) {
        throw new Error('Expected the local Linux process namespace.');
    }
    return boot;
}

function parseProcessStat(pid, stat) {
    const endName = stat.lastIndexOf(')');
    if (!stat.startsWith(pid + ' (') || endName < 0 || stat[endName + 1] !== ' ') {
        throw new Error('Unexpected Startup process stat.');
    }
    // The command name can contain parentheses and spaces. Field 22 begins
    // 19 fields after the state, which immediately follows the final bracket.
    const fields = stat.slice(endName + 2).trim().split(/\s+/u);
    const [state] = fields;
    const startTicks = fields[19];
    if (!/^[A-Za-z]$/u.test(state) || !/^[0-9]{1,20}$/u.test(startTicks ?? '')) {
        throw new Error('Unexpected Startup process identity.');
    }
    return { state, startTicks };
}

async function inspectProcess(pid) {
    try {
        return parseProcessStat(pid, await readFile('/proc/' + pid + '/stat', 'utf8'));
    } catch (error) {
        if (error.code !== 'ENOENT' && error.code !== 'ESRCH') throw error;
        // A process can exit between opening and reading its procfs stat.
        // Procfs can also hide a live process. Require ESRCH from signal zero
        // before treating the process as absent.
        try {
            process.kill(pid, 0);
        } catch (probeError) {
            if (probeError.code === 'ESRCH') return null;
            throw probeError;
        }
        throw new Error('The Startup process exists but its identity could not be read.');
    }
}

// The trusted launch adapter supplies the PID it owns before rollback.
// Reports are scoped to this pin and consumed by observeStartupRollback.
export async function pinLinuxStartupProcess({ bootId, launchId, pid }) {
    if (process.platform !== 'linux' || !identity.test(bootId ?? '') || !identity.test(launchId ?? '') ||
        !Number.isInteger(pid) || pid <= 0 || pid > 0x7fffffff) {
        throw new TypeError('Expected one owned Linux Startup launch.');
    }
    const boot = await systemBootId();
    const processIdentity = await inspectProcess(pid);
    if (!processIdentity || /^[XZx]$/u.test(processIdentity.state) || await systemBootId() !== boot) {
        throw new Error('Could not pin a live Startup process.');
    }
    const renderer = Object.freeze({ bootId, launchId, systemBootId: boot, pid, startTicks: processIdentity.startTicks });

    async function observeExit(expected, signal) {
        if (Object.keys(renderer).some((key) => renderer[key] !== expected?.[key])) return null;
        try {
            while (!signal.aborted) {
                if (await systemBootId() !== boot) return null;
                const current = await inspectProcess(pid);
                if (!current || current.startTicks !== renderer.startTicks) {
                    return await systemBootId() === boot && !signal.aborted
                        ? { ...renderer, exitObserved: true }
                        : null;
                }
                await delay(25, undefined, { signal });
            }
        } catch (_) {
            // Unreadable or ambiguous identity and cancellation leave no proof.
        }
        return null;
    }
    return { renderer, observeExit };
}
