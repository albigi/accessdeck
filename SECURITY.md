# Security policy

## Reporting a vulnerability

Please **do not** open a public issue for security problems. Report them privately through
[GitHub private vulnerability reporting](https://github.com/albigi/accessdeck/security/advisories/new).
Include the version (`accessdeck --version`), steps to reproduce, and the impact you observed.

You should receive an acknowledgement within a few working days. Fixes are released as a new version and noted in the
GitHub release.

## Scope

AccessDeck runs with the signed-in user's delegated permissions. Reports are especially welcome for:

- tokens, TAP codes or other secrets being written to disk, logs or the terminal scrollback;
- requests sent to the wrong tenant or as the wrong account;
- actions performed without the user's confirmation;
- vulnerabilities in the release pipeline or published binaries.

Misconfigured tenant policies (PIM role settings, TAP policy, Conditional Access) are out of scope.
