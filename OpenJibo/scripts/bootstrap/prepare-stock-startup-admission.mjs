import { createHash } from 'node:crypto';
import { readFile, writeFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';

const stockSha256 = 'aa5a7f9a6bb15edc4d41d72d76b2614cf3ddc26b568b817799bfa7a0fd5332e8';
const launch = '    $BIN_DIR/$PROCESS -c $CFG_DIR/$PROCESS.json --daemon';
const hookRoot = '/usr/local/bin/jibo-ssm/lib/openjibo-startup-ota';
const electronByProfile = new Map([
    ['ssm-3.8.3', '/usr/local/electron/electron'],
    ['ssm-14.2.9', '/usr/bin/electron/electron'],
]);
const gate = [
    '    if ! /usr/bin/flock -n 9; then',
    '        echo "System Manager start is already in progress or the startup lock is unavailable." >&2',
    '        exit 1',
    '    fi',
    '    if check_running; then',
    '        echo "System Manager is already running. Startup maintenance cannot be applied." >&2',
    '        exit 1',
    '    fi',
    "    openjibo_native_config=$(ELECTRON_RUN_AS_NODE=1 /usr/local/electron/electron -e '" +
        `var root = "${hookRoot}"; ` +
        'require(root + "/stock-startup-waiting-recovery.js").beforeNativeStart(' +
        'require(root + "/waiting-recovery-config.js")).then(function (result) { ' +
        'process.stderr.write(JSON.stringify(result) + "\\n", function () { ' +
        'process.stdout.write((result.nativeConfig || "") + "\\n", function () { process.exit(0); }); }); }, function (error) { ' +
        'process.stderr.write(error.message + "\\n", function () { process.exit(1); }); });' + "') || exit 1",
].join('\n');

export function prepareAdmission(source, profile = 'ssm-3.8.3') {
    const electron = electronByProfile.get(profile);
    if (!electron) throw new Error('Unknown stock Startup admission profile.');
    if (source.split(launch).length !== 2) throw new Error('Could not locate the unique stock start command.');
    const body = gate.replace('/usr/local/electron/electron', electron) + '\n' +
        '    $BIN_DIR/$PROCESS -c "${openjibo_native_config:-$CFG_DIR/$PROCESS.json}" --daemon 9>&-\n' +
        '    exit "$?"';
    return source.replace(launch, '    (\n' + body.split('\n').map(line => '    ' + line).join('\n') +
        '\n    ) 9>>/run/openjibo-startup-admission.lock || return 1');
}

export async function prepareAdmissionFile(input, output, expectedSha256 = stockSha256, profile) {
    const bytes = await readFile(input);
    if (createHash('sha256').update(bytes).digest('hex') !== expectedSha256) {
        throw new Error('Stock S78 SHA-256 does not match the reviewed study firmware.');
    }
    await writeFile(output, prepareAdmission(bytes.toString('utf8'), profile), { flag: 'wx', mode: 0o700 });
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
    try {
        const [input, output, ...extra] = process.argv.slice(2);
        if (!input || !output || (extra.length !== 0 && (extra.length !== 2 || extra[0] !== '--profile'))) {
            throw new Error('Usage: node prepare-stock-startup-admission.mjs DETACHED_STOCK_S78 NEW_PRIVATE_CANDIDATE [--profile ssm-3.8.3|ssm-14.2.9]');
        }
        await prepareAdmissionFile(input, output, undefined, extra[1]);
        console.log('Prepared the detached System Manager pre-start gate.');
    } catch (error) {
        console.error(error.message);
        process.exitCode = 1;
    }
}
