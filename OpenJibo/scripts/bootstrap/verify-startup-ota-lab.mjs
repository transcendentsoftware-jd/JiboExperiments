import { createHash, KeyObject, verify } from 'node:crypto';

const target = {
    schema: 'openjibo.startup-ota-lab-offer.v1',
    channel: 'lab',
    profile: 'ssm-3.8.3-int-developer',
    component: 'openjibo-startup',
    fromVersion: '0.3.0',
    toVersion: '0.3.1',
};
const fields = [...Object.keys(target), 'sequence', 'expiresAtMs', 'sizeBytes', 'sha256'];
const maxPackageBytes = 4 * 1024 * 1024;

// Caller supplies the trusted key, clock and confirmed sequence from outside
// the offer. This host fixture never installs or advances the sequence.
export function verifyStartupLabOffer({ metadata, signature, packageBytes, publicKey,
    optedIn, converted, profile, installedVersion, confirmedSequence, nowMs }) {
    if (optedIn !== true || converted !== true || profile !== target.profile ||
        installedVersion !== target.fromVersion)
        return { accepted: false, reason: 'ineligible' };

    if (!Number.isSafeInteger(nowMs) || nowMs < 0 ||
        !Number.isSafeInteger(confirmedSequence) || confirmedSequence < 0)
        return { accepted: false, reason: 'invalid-trust-input' };

    const artifact = readSignedStartupLabOffer({ metadata, signature, publicKey });
    if (!artifact.accepted) return artifact;
    const { offer } = artifact;
    if (offer.expiresAtMs <= nowMs || offer.sequence <= confirmedSequence)
        return { accepted: false, reason: 'expired-or-stale' };
    return verifyStartupLabPackage(offer, packageBytes);
}

// A confirmed installation keeps its signed byte identity after offer expiry.
export function verifyStoredStartupLabPackage({ metadata, signature, packageBytes, publicKey }) {
    const artifact = readSignedStartupLabOffer({ metadata, signature, publicKey });
    return artifact.accepted ? verifyStartupLabPackage(artifact.offer, packageBytes) : artifact;
}

function readSignedStartupLabOffer({ metadata, signature, publicKey }) {
    if (!(publicKey instanceof KeyObject) || publicKey.type !== 'public' ||
        publicKey.asymmetricKeyType !== 'ed25519')
        return { accepted: false, reason: 'invalid-trust-input' };

    if (!Buffer.isBuffer(metadata) || metadata.length > 4096 ||
        !Buffer.isBuffer(signature) || signature.length !== 64 ||
        !verify(null, metadata, publicKey, signature))
        return { accepted: false, reason: 'unverified-metadata' };

    let offer;
    let offerText;
    try {
        offerText = new TextDecoder('utf-8', { fatal: true }).decode(metadata);
        offer = JSON.parse(offerText);
    } catch {
        return { accepted: false, reason: 'invalid-metadata' };
    }
    if (!offer || typeof offer !== 'object' || Array.isArray(offer) ||
        Object.keys(offer).length !== fields.length ||
        fields.some((name) => !Object.hasOwn(offer, name)) ||
        !Number.isSafeInteger(offer.sequence) || offer.sequence <= 0 ||
        !Number.isSafeInteger(offer.expiresAtMs) || offer.expiresAtMs <= 0 ||
        !Number.isSafeInteger(offer.sizeBytes) || offer.sizeBytes <= 0 ||
        offer.sizeBytes > maxPackageBytes ||
        typeof offer.sha256 !== 'string' || !/^[a-f0-9]{64}$/u.test(offer.sha256) ||
        offer.sha256.length !== 64)
        return { accepted: false, reason: 'invalid-metadata' };
    // The offer is flat. Count JSON property tokens before relying on the
    // parsed keys, since JSON.parse retains only the last duplicate field.
    const propertyCount = [...offerText.matchAll(/"(?:[^"\\]|\\[\s\S])*"(\s*:)?/gu)]
        .filter((match) => match[1]).length;
    if (propertyCount !== fields.length)
        return { accepted: false, reason: 'invalid-metadata' };
    if (Object.entries(target).some(([name, value]) => offer[name] !== value))
        return { accepted: false, reason: 'wrong-target' };
    return { accepted: true, offer };
}

function verifyStartupLabPackage(offer, packageBytes) {
    if (!Buffer.isBuffer(packageBytes) || packageBytes.length !== offer.sizeBytes ||
        createHash('sha256').update(packageBytes).digest('hex') !== offer.sha256)
        return { accepted: false, reason: 'package-mismatch' };

    return { accepted: true, sequence: offer.sequence, version: offer.toVersion };
}
