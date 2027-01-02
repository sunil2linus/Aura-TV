# Signing Windows updates

Aura TV for Windows replaces itself only with a release whose description is signed by a key it already trusts.
`update-keys.json` lists the public keys. **While that list is empty, updates are never installed automatically.** The app
still downloads the exact version, checks its size, SHA-256 and contents, puts the ZIP in Downloads and asks the user to
unpack it. A checksum published beside the ZIP finds a damaged download. It does not prove who made the release.

## Setting it up (once, by the owner)

Needs OpenSSL, which comes with Git for Windows (open **Git Bash**).

1. Make the key pair in a folder outside any repository or synced folder:

   ```
   mkdir -p ~/aura-signing && cd ~/aura-signing
   openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out aura-update-private.pem
   openssl pkey -in aura-update-private.pem -pubout -out aura-update-public.pem
   ```

2. Copy `aura-update-private.pem` to an offline backup, such as a USB stick kept in a drawer.
3. On GitHub: **Settings > Environments > New environment**, named `windows-release`. Under *Deployment branches*, allow only
   `aura-tv`. Add the secret `AURA_UPDATE_SIGNING_KEY` with the whole text of `aura-update-private.pem`.
4. Put the **public** key in `update-keys.json`. `python tools/windows-update-manifest.py public <private key file>` prints the
   entry on a computer with Linux or macOS. Otherwise give `aura-update-public.pem` to whoever changes the file. Its text
   between the BEGIN and END lines, without line breaks, is `spki`. Choose an `id` such as `2027`.
5. Delete the private key from the computer once the backup is made.

The private key never goes into the repository, an issue, a chat, a pull request build or an artifact.

## What happens from then on

- The release job signs on `aura-tv` only. Pull requests and test builds never see the key.
- With a key listed and the secret missing or wrong, the release stops before anything is published.
- The first version with the key still has to reach each PC by the old way or by hand. Every later one installs itself.

## Changing the key

1. Make a second pair and add its public key to `update-keys.json`, keeping the first. Release that version signed with the
   **first** key.
2. Once every PC runs that version, put the second private key in the secret and remove the first public key in a later release.

A PC that skipped the version in step 1 is offered a download it refuses. It then needs one update by hand.

If the key is lost, or someone else may have it: remove the secret, make a new pair, replace the list, and ask for one update by
hand. Versions that trust the old key keep trusting it until then, so remove the affected release files as well.

## How a swap is undone

`.aura-update` in the program's folder holds the replaced files until the new version's page has come up. If a file could not
be replaced, the PC lost power, the new version crashed or its page did not come up in three starts, the next start puts the
previous version back. Accounts and settings are in `%LOCALAPPDATA%\AuraTV` and are not part of it.
