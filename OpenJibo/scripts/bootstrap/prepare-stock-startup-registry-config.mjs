import { readFile, writeFile } from 'node:fs/promises';
import { posix } from 'node:path';
import { pathToFileURL } from 'node:url';

export function prepareRegistryConfig(source, root) {
    if (typeof root !== 'string' || !posix.isAbsolute(root) || root === '/' ||
        posix.normalize(root) !== root || root.endsWith('/')) {
        throw new Error('Expected an absolute, normalized maintenance root in the detached image.');
    }
    const settings = JSON.parse(source);
    const manager = settings?.SystemManager;
    const port = settings?.WebCore?.serverPort;
    const paths = manager?.skill?.path;
    if (!Number.isInteger(port) || port < 1 || port > 65535 || !paths ||
        Object.keys(paths).sort().join(',') !== 'devs,jibo' ||
        !Array.isArray(paths.jibo) || !Array.isArray(paths.devs)) {
        throw new Error('Expected a stock System Manager config with both discovery paths.');
    }
    manager.skill.path = { jibo: [posix.join(root, 'jibo')], devs: [posix.join(root, 'developer')] };
    return JSON.stringify(settings) + '\n';
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
    try {
        const [input, root, output, ...extra] = process.argv.slice(2);
        if (!input || !root || !output || extra.length) {
            throw new Error('Usage: node prepare-stock-startup-registry-config.mjs DETACHED_MANAGER_JSON MAINTENANCE_ROOT NEW_CONFIG');
        }
        const source = await readFile(input, 'utf8');
        await writeFile(output, prepareRegistryConfig(source, root), { flag: 'wx', mode: 0o600 });
    } catch (error) {
        console.error(error.message);
        process.exitCode = 1;
    }
}
