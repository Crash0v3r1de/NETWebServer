# Security

## Reporting a hole

**Please do not open a public issue.** Use *Security → Report a vulnerability* on the GitHub page of this project. Only the maintainers can read it.

Helpful are:

- the version (`netwebserver -v`) and the system,
- the smallest configuration that shows it, without passwords and keys,
- the request or the steps, and what happened,
- what somebody could do with it.

If the program ended or logged `E1099`, add those lines of the error log.

This is a small project, so there is no promised time for an answer and no reward. You will be named in the description of the fix if you want.

## Versions

Only the newest state of `main` gets fixes. There are no releases yet.

## What counts

| Yes | No |
|---|---|
| Reading files outside `root`, or that a rule forbids | Missing headers such as `Content-Security-Policy`: the site sets them |
| Getting around passwords, keys, tokens, `allow`, `deny` or limits | A configuration that opens something on purpose, such as `proxy_ssl_verify off` |
| A request that this server and one behind it understand differently | Somebody who can already change the configuration |
| Ending the program, or using memory without limit, from outside | A flood that only fills the line |
| Data of one client in the response or log of another | Results of a scanner without an explanation |
| More rights for the accounts of the server or of a PHP pool | |

Please test only on your own machines.

What the server protects and what it does not is in [docs/security.md](docs/security.md), and what tests have found so far in [docs/security-tests.md](docs/security-tests.md).
