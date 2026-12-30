# Staging credential proof

The optional staging operation verifies a fresh signed request from a credential already in the trusted runtime registry. It issues no token, records no ownership and enables no paid operation. The registration writer consumes an independently reviewed approval in a separate transaction.

## Isolated staging profile

Set `OpenJibo:StagingCredentialProof:RunIsolated` on the dedicated
`openjibo-royal-proof.whitedesert-75a02bce.centralus.azurecontainerapps.io` app.
This mode exposes only health and proof. It starts no normal robot API, portal or
paid services. Use only HTTPS ingress and no extra target ports. The app requires
the dedicated pairing evidence key, exactly one trusted credential and a TLS-verified
`ReplayConnectionString` for `openjibo_royal_proof` on the staging PostgreSQL server
under `openjibo_royal_staging_replay`. The proof refuses legacy account fallback.
The ingress must preserve the original Host and supply the trusted HTTPS scheme.
Avoid capturing nonce, body or signature headers.

All fields below are under `OpenJibo:StagingCredentialProof`. The operation is disabled unless explicitly enabled. The configured window must be at most 120 seconds from the time of a request.

| Setting | Purpose |
| --- | --- |
| `Enabled` | Opt in for an isolated managed staging window |
| `ChallengeDigest` | Unpadded base64url SHA-256 of the literal domain `openjibo-staging-credential-proof-v1`, one NUL byte, then the 32 random challenge bytes |
| `ExpectedBinding` | Private full environment-keyed binding from the independently reviewed credential inventory |
| `ExpiresUnixSeconds` | UTC expiry, in Unix seconds |

Generate a new nonce for each attempt. Deliver its canonical 43-character base64url encoding only through an independently authenticated channel to the selected robot. On Royal, use ordinary SSH pinned to the already verified host key, with the nonce on standard input. The stock Node operator helper reads the credential in place, signs `POST /` for target `OpenJibo.StagingCredentialProof` in scope `api/jibo`, and sends it through verified TLS directly to staging. It prints only the receipt digest and verification time from staging, after matching the digest to its submitted challenge. Retain this output privately with the pinned-host evidence. Never disclose the proof headers, raw credential, evidence key or nonce.

The verifier requires the signed host, target, scope, actual body hash and a timestamp no more than 30 seconds old or five seconds in the future. It checks the full expected binding before atomically consuming the **challenge digest**, so a re-signed request cannot reuse the window. The response returns no binding, credential or token. Errors and disabled requests return no proof. An ambiguous response after consumption requires a new window and a new challenge.

The receipt links a request signed with the expected credential to the pinned unit that received the nonce. It cannot establish that an exportable secret has no other copies. Require separate per-unit credential provenance or a provisioned unique staging credential before recording an approval for Royal. Match the private receipt to the replay ledger and require the current enrollment epoch. Attended physical confirmation through the pairing challenge remains a separate step.

Before live use, verify the hosted TLS scheme and explicit registry, function-only replay admission, non-production routing, fail-closed invalid or replayed responses and private receipt retention. Keep shared paid fallback disabled.
