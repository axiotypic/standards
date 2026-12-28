# Security policy

## Supported versions

Only the latest release is supported. A fix goes into the next release.

## What to report

Report a problem in private if someone could use it to harm a repository that takes these standards, or
the people who rely on it. Examples are:

- A checkout, such as a pull request from a fork, that makes the check run a command, or read or write a
  file outside the checkout.
- A way to make the check pass on a copy that was edited, or on a pin that is not a release.
- A sync that writes to a repository its settings do not name.
- A way for someone else to change a published release, or the workflow that publishes it.

If a mistake has no effect on security, open a
[public issue](https://github.com/axiotypic/standards/issues/new/choose). If you are unsure, report it
in private.

## Report a problem

Do not open a public issue or pull request for a security problem. Report it in private on GitHub:

1. Sign in to GitHub and open the
   [private report form](https://github.com/axiotypic/standards/security/advisories/new).
2. Name the release. Say what an attacker could do, and give the steps that show the problem.
3. Submit the report.

## What to expect

- **Who can read it.** Only you, the maintainers and the people that they add can read the report.
- **A reply within 7 days.** A maintainer aims to tell you by then that the report arrived, and may ask
  you questions. If you hear nothing, add a comment to the report.
- **No set time for a fix.** It depends on the problem. If the maintainers accept the report, they can
  prepare the fix in private with you.
- **Please keep it private** while the report is open. If you plan to publish your findings, say when in
  the report.
