# NETWebServer.Php.Contracts

What the web server and `netwebserver-php-host` must agree on: the settings of a `php_pool`, the names of its service, account and pipes, and the messages about its state.

- **Input trusted:** the configuration. A `PoolStatus` comes from an account that runs PHP scripts, so the web server reads it strictly.
- **Must not:** start processes, connect to anything, or know about HTTP.
