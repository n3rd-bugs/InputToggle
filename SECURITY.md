# Security policy

## Supported versions

Only the latest release receives fixes.

## Reporting a vulnerability

Please report vulnerabilities privately through GitHub:
**Security > Report a vulnerability** on
<https://github.com/n3rd-bugs/InputToggle/security/advisories/new>.
Do not open a public issue for a vulnerability. If that form is not
available, open an issue titled "Security contact request" without any
details, and you will be contacted.

Include the version (`InputToggle.exe --version --out <file>`), what you did,
what happened, and what you expected. Output of `--status` or `--selftest`
contains your Windows user name and device instance IDs (some include a
serial number); remove them before you share it. This is a small project maintained in
spare time: expect a first answer within a couple of weeks, and a fix as fast
as its severity calls for.

## Threat model in short

InputToggle has two parts:

- the tray application, which runs as the signed-in user with normal rights
  (it exits if it is started elevated from a UAC account), and
- `InputToggleHelper.exe`, the only elevated part. It is started only by the
  on-demand scheduled task `\InputToggle\Apply`, which the installer
  registers for the installing account, and by the task
  `\InputToggle\SiteBlock` (SYSTEM, `--siteblock-enforce`: applies the saved
  site-blocking settings). It runs from `C:\Program Files\InputToggle`,
  which only administrators can change.

The helper treats its request file (in the user's profile) as untrusted: it
enforces a size limit, path and link checks, a 60-second freshness window, an
action whitelist and a strict instance-id format, and it only enables or
disables **Mouse- and Keyboard-class** device nodes, never persistently.
For site blocking it checks a 4-digit PIN (salted PBKDF2 hash readable only by
Administrators and SYSTEM; 5 wrong tries, then one per 15 minutes) before it
changes the settings, and it writes only well-formed host names into the
hosts file, between its own marker lines.

In scope, for example:

- a way to make the helper (or the installer or uninstaller, which run
  elevated) do anything other than switch Mouse/Keyboard devices on or off,
- a way to read or write files with elevated rights through InputToggle,
- a way for another account to use the task or the helper,
- a way to make a switched-off device survive a restart,
- a way for a non-administrator to change the site-blocking settings or
  allow blocked sites without the PIN, or to read the PIN hash,
- a way to make the helper write anything into the hosts file other than
  its own block of validated host names.

Known and accepted (see the README's *Security model*):

- any program running as the installing user can switch that user's Mouse
  and Keyboard devices off or on through the task (non-persistently),
- the release binaries are not code-signed,
- site blocking does not hold against an administrator (who can edit the
  hosts file), a VPN, a proxy or a browser's own DNS server; a 4-digit PIN
  can eventually be guessed at one try per 15 minutes; any program running as
  the installing user can end an allowance early, set the first PIN while
  none is set, or read the PIN from the request file in the second or so it
  exists (such a program can also read that user's typing).
