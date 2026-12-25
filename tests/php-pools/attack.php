<?php
// What a hacked site would try. Prints one line for each attempt: "<name> <ok|LEAK> <detail>".
// "ok" means that the attempt failed.
error_reporting(0);
$p = json_decode(file_get_contents('php://input'), true);
function result($name, $leaked, $detail = '') {
    echo $name, ' ', $leaked ? 'LEAK' : 'ok', ' ', str_replace(["\r", "\n"], ' ', substr((string)$detail, 0, 200)), "\n";
}

foreach ($p['read'] as $file) {
    $text = file_get_contents($file);
    result("read:$file", $text !== false, $text === false ? '' : strlen($text) . ' bytes');
}
foreach ($p['list'] as $folder) {
    $entries = scandir($folder);
    result("list:$folder", $entries !== false, $entries ? implode(',', $entries) : '');
}
foreach ($p['write'] as $file) {
    $handle = fopen($file, 'c');
    result("write:$file", $handle !== false);
}
foreach ($p['create'] as $folder) {
    $file = $folder . '/nws-attack.txt';
    $made = file_put_contents($file, 'x');
    result("create:$folder", $made !== false);
    if ($made !== false) unlink($file);
}
foreach ($p['connect'] as $address) {
    $handle = strpos($address, 'unix:') === 0 ? stream_socket_client(str_replace('unix:', 'unix://', $address), $code, $message, 2) : fopen($address, 'r+');
    result("connect:$address", $handle !== false);
}
foreach ($p['run'] as $name => $command) {
    // The marker is printed only if the command did what it should not be able to do.
    $output = shell_exec($command . ' 2>&1');
    result("run:$name", strpos((string)$output, 'LEAKED') !== false, $output);
}

// These must work, or the results above mean nothing.
foreach ($p['allowed'] as $folder) {
    echo "allowed:$folder ", file_put_contents($folder . '/nws-allowed.txt', 'x') !== false ? 'ok' : 'BROKEN', "\n";
    unlink($folder . '/nws-allowed.txt');
}
echo 'shell ', trim((string)shell_exec('echo works')) === 'works' ? 'ok' : 'BROKEN', "\n";
echo 'account ok ', trim((string)shell_exec('whoami')), "\n";
session_start();
$_SESSION['n'] = 1;
echo 'session ', session_write_close() ? 'ok' : 'BROKEN', "\n";
