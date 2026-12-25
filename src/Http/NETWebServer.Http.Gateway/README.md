# NETWebServer.Http.Gateway

Finds out who is calling (`auth_basic`, `auth_api_key`, `auth_jwt`, `auth_request`), says which web sites may call (`cors_*`), and sends copies of requests elsewhere (`mirror`).

- **Input trusted:** none from clients. The files with users and keys belong to the administrator. An answer of the location that `auth_request` or `auth_jwt_key_request` names is believed.
- **In doubt nobody gets in.** No keys, no answer, or an unexpected answer refuses the request.
- **A name counts only after a check.** `$remote_user`, `$api_key_name` and `$jwt_claim_*` are empty before it, and limits with such a key wait for it.
- **Passwords:** PBKDF2 with SHA-256, and SHA-256 or SHA-512 crypt. Weaker forms are refused when the configuration is read. Only a few are checked at the same time, so that guessing cannot use all processors, and an unknown name costs as much as the first one in the file.
- **API keys** are random and only their SHA-256 is in the file. A fast hash is enough for them, because nobody can guess 256 random bits.
- **Tokens** are read by `NETWebServer.Protocols.Jwt`, which has the rules. A new key set is fetched at most every 10 seconds, whatever clients send.
- **Copies** never delay the client. Their number and size are limited, and their bodies count in the memory budget.
- **Must not:** write a password, key or token to a log.
