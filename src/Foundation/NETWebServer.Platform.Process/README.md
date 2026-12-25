# NETWebServer.Platform.Process

Starts and ends other programs, and creates the pipes through which they are reached. .NET cannot hand a chosen pipe or socket to a new process, so this calls the system directly.

- **Used by:** `netwebserver-php-host` only. The web server must never contain it, so that a flaw in the web server is not a way to start programs. A test checks this.
- **Input trusted:** paths and arguments come from the configuration, never from a request.
- A child gets only the handles that are named for it.
- On Windows each child is in a job object, which limits its memory and its own children. When the job is closed, which also happens if this program is killed, Windows ends all of them.
- On Linux each child has its own process group, which is killed as a whole.
