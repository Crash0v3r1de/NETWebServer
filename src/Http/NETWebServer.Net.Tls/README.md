# NETWebServer.Net.Tls

TLS on top of a `Transport`, using `SslStream`: Schannel on Windows and OpenSSL on Linux. No cryptography is written here.

- **Input trusted:** none. A failed handshake costs one connection and one log line.
- **Limits enforced:** the number of handshakes at the same time. When it is reached, the oldest unfinished one is ended, so clients that never finish cannot keep others out. TLS memory is charged to the memory budget.
- **Only TLS 1.2 and 1.3.** Renegotiation is off. Schannel offers TLS 1.3 from Windows 11 and Server 2022 on.
- **Client certificates belong to the server that asked for them.** The HTTP layer answers 421 when a request names a server with other rules, and sessions are not resumed when certificates are asked for.
- **Nothing is downloaded** to check a certificate, because a client could choose the address.
- **Private keys** that every account can read are refused. On Windows, Schannel needs a key in a key store, so .NET keeps an encrypted copy in the profile of the service account until the certificate is unloaded.
- **Intermediate certificates on Windows** are copied by .NET to the "Intermediate Certification Authorities" store of the service account, because Schannel sends only what it finds there. They stay there after the server stops. Root certificates in the file are left out.
- **Must not:** know about HTTP.
