# Novora Windows Code Signing Policy

## Status

Novora plans to use the SignPath Foundation free code-signing service for
public Windows releases after the project and its Windows build sources have
been made public and the application has been approved. Releases must not be
advertised as publisher-signed until the signing request has completed and the
final installer has been verified.

Free code signing is provided by SignPath.io; the certificate is owned by
SignPath Foundation. The signing private key is not stored in this repository
or in GitHub Actions.

## Source and build

- Windows source repository: `PikaNova/novora-windows`
- Main application source repository used by the public release workflow: `PikaNova/Novora`
- The private `PikaNova/Novora-future` checkout may be used for local development, but it is not used as the provenance for a public signed release.
- License: GNU Affero General Public License v3.0
- Build entry point: `build.ps1`
- Installer definition: `Novora.iss`
- Target platform: Windows x64

The signed artifacts are built from the public source repositories and the
repository build scripts. The build workflow must not contain private keys,
PFX files, certificate passwords, access tokens, database credentials, or
other secrets.

## Review and approval

- Contributors submit changes through GitHub pull requests.
- Maintainers review source and build changes before merge.
- A Novora maintainer approves every production signing request.
- Pull-request builds must never receive production signing credentials.
- Release signing is allowed only from a protected release workflow after the
  release commit and artifact have been reviewed.

## Artifacts covered by signing

The signing request may cover the Windows executable and library files shipped
in the release payload, and the final `Novora-Setup-<version>.exe` installer.
The Novora update manifest signature (`release-manifest.sig`) and payload
integrity signature (`payload-hashes.sig`) are separate application trust
artifacts and do not replace Authenticode signing.

## Privacy statement

Novora does not transmit information to other networked systems unless the
user or operator explicitly requests an operation that requires network
access. The installer and updater may contact configured update or release
endpoints when the user starts an update check or when an update is approved.
Third-party runtimes and services bundled with or used by Novora remain subject
to their own licenses and privacy statements.

## Incident response

If a signing credential, workflow token, or release artifact is exposed, the
maintainer must revoke or rotate the affected credential, stop the affected
release workflow, and publish a corrected release if required. A signed
artifact is never modified after signing; a changed artifact must be signed
again.
