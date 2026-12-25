# NETWebServer.Protocols.Jwt

Reads signed JSON Web Tokens (RFC 7519) and sets of keys (RFC 7517), and checks signatures and claims. The time is a parameter.

- **Input trusted:** none. A token comes from a client, and a key set may come over the network.
- **The key decides what an algorithm may be, never the token alone.** A key belongs to one family (RSA, one elliptic curve, or a secret), so a public key can never be used as a secret. The algorithm must also be one that the caller allows. `none` does not exist here.
- **Weak keys are not used:** RSA below 2048 bits or with an exponent below 3, secrets shorter than the hash. A key set with a private key is refused as a whole, because then it is not a secret any more.
- **One way to read a token:** strict base64url without padding or spare bits, valid UTF-8, no name twice at any depth, no `crit`, no encryption, at most 16 KB and 16 levels.
- **Must not:** fetch keys, read files or look at a clock.
