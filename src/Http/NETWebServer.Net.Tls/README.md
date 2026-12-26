# NETWebServer.Net.Tls

TLS on top of a `Transport`, using `SslStream`: Schannel on Windows and OpenSSL on Linux. `QuicServer` accepts QUIC connections, using `System.Net.Quic` and MsQuic. No cryptographic algorithm is written here.

- **Input trusted:** none. A failed handshake costs one connection and one log line.
- **Limits enforced:** the number of handshakes at the same time. When it is reached, the oldest unfinished one is ended, so clients that never finish cannot keep others out. TLS memory is charged to the memory budget. On Linux, OpenSSL frees its buffers while a connection waits (`OpenSslSettings` in `NETWebServer.Platform`).
- **Only TLS 1.2 and 1.3.** Renegotiation is off. Schannel offers TLS 1.3 from Windows 11 and Server 2022 on.
- **Client certificates belong to the server that asked for them.** The HTTP layer answers 421 when a request names a server with other rules, and sessions are not resumed when certificates are asked for.
- **Nothing is downloaded** to check a certificate, because a client could choose the address.
- **Private keys** that every account can read are refused, on Windows also those that all signed-in users can read. On Windows, Schannel needs a key in a key store, so .NET keeps an encrypted copy in the profile of the service account until the certificate is unloaded.
- **Intermediate certificates on Windows** are copied by .NET to the "Intermediate Certification Authorities" store of the service account, because Schannel sends only what it finds there. They stay there after the server stops. Root certificates in the file are left out. Windows also keeps the first chain of a certificate until the process ends, so a changed one is reported in the error log.
- **Keys with a password** are opened by .NET. Only the form that OpenSSL wrote before version 3 is unpacked here (`EncryptedKey`), with the ciphers of .NET.
- **One thread at a time in OpenSSL.** SslStream lets a connection be read and written at once, but does not protect the end of sending (`ShutdownAsync`) against a reader, which corrupts native memory. `SecureTransport` keeps the two apart.
- **QUIC** asks for the same certificates and the same rules as TCP. A client is counted against its limits before the certificate is used. On Linux several programs could share a UDP port without noticing, so it is checked to be free first.
- **QUIC streams** are closed with `QuicStreams.CloseAsync`, because .NET 10 forgets 32 bytes of memory for each stream that was written to.
- **Must not:** know about HTTP.
