<?php
// Run in a disposable PHP container with --network none. Tests only fixtures.
// Usage: php php-smoke.php /path/to/password_local.php
$root = sys_get_temp_dir() . '/localfleet-php-' . bin2hex(random_bytes(5));
mkdir($root);
copy($argv[1], $root . '/password_local.php');
copy(__DIR__ . '/php-tools-fixture.php', $root . '/tools.php');
copy(dirname($argv[1]) . '/localfleet.php', $root . '/localfleet.php');
copy(dirname($argv[1]) . '/password.php', $root . '/password.php');
file_put_contents($root . '/language.php', '<?php require_once "tools.php"; $json_data=["Language"=>"en"]; function t($key) { echo htmlspecialchars($key); } function get_text($key) { return $key; }');
file_put_contents($root . '/menu.php', '<?php function menu($name) {}');
$server = proc_open(['php', '-S', '127.0.0.1:18080', '-t', $root],
    [0 => ['file', '/dev/null', 'r'], 1 => ['file', '/dev/null', 'w'], 2 => ['file', '/dev/null', 'w']], $pipes);
if (!is_resource($server)) throw new RuntimeException('PHP test server failed');
$cookie = '';
function check($condition, $message) { if (!$condition) throw new RuntimeException($message); }
function request_page($id, $data = null, $page = 'password_local.php') {
    global $cookie;
    $headers = 'Cookie: ' . $cookie . "\r\n";
    if ($data !== null) $headers .= "Content-Type: application/x-www-form-urlencoded\r\n";
    $context = stream_context_create(['http' => ['method' => $data === null ? 'GET' : 'POST',
        'header' => $headers, 'content' => $data === null ? '' : http_build_query($data),
        'ignore_errors' => true, 'follow_location' => 0, 'timeout' => 3]]);
    $body = file_get_contents('http://127.0.0.1:18080/' . $page . ($id === null ? '' : '?id=' . $id), false, $context);
    foreach ($http_response_header as $header) {
        if (preg_match('/^Set-Cookie: ([^;]+)/i', $header, $match)) $cookie = $match[1];
    }
    return [$body, implode("\n", $http_response_header)];
}
try {
    for ($i = 0; $i < 30; $i++) {
        $probe = @fsockopen('127.0.0.1', 18080);
        if ($probe) { fclose($probe); break; }
        usleep(100000);
    }
    [$body, $headers] = request_page('-1');
    check(strpos($body, 'Sign in with Tesla') !== false, 'New vehicle login missing');
    check(stripos($headers, 'HttpOnly') !== false && stripos($headers, 'SameSite=Lax') !== false, 'Session cookie flags missing');
    check(preg_match('/name="csrf" value="([a-f0-9]+)"/', $body, $match) === 1, 'CSRF token missing');
    $csrf = $match[1];
    [$body] = request_page('-1', ['action' => 'login', 'csrf' => 'invalid']);
    check(strpos($body, 'Page expired') !== false, 'Invalid CSRF accepted');
    [$body, $headers] = request_page('-1', ['action' => 'login', 'csrf' => $csrf]);
    check(strpos($headers, '303 See Other') !== false, 'Login must redirect');
    check(strpos($headers, 'Location: https://auth.tesla.com/') !== false, 'Tesla redirect missing');
    check(strpos($headers . $body, 'private-test-handle') === false, 'Private handle disclosed');
    [$body] = request_page('-1');
    check(strpos($body, 'Tesla sign-in successful.') !== false && strpos($body, 'not been saved yet') !== false, 'Successful login feedback missing');
    check(strpos($body, 'TEST0000000000001') !== false && strpos($body, 'TEST0000000000002') !== false, 'Vehicle list incomplete');
    check(strpos($body, 'One &lt;script&gt;') !== false && strpos($body, 'One <script>') === false, 'Vehicle name is not escaped');
    check(strpos($body, 'access_token') === false && strpos($body, 'refresh_token') === false, 'Tokens in markup');
    [$body, $headers] = request_page('-1', ['action' => 'save', 'csrf' => $csrf, 'vin' => 'TEST0000000000001']);
    check(strpos($headers, 'Location: password_local.php?id=13') !== false, 'Saved vehicle redirect missing');
    [$body] = request_page('13');
    check(strpos($body, 'Vehicle saved.') !== false && strpos($body, 'Renew authorization') !== false, 'Renewal page missing');
    preg_match('/name="csrf" value="([a-f0-9]+)"/', $body, $match);
    request_page('13', ['action' => 'login', 'csrf' => $match[1]]);
    [$body] = request_page('13');
    check(strpos($body, 'value="TEST0000000000001" selected') !== false, 'Existing VIN not selected');
    check(strpos($body, 'name="freesuc" checked') !== false, 'Existing free supercharging setting lost');
    check(strpos($body, 'Apply new credentials') !== false, 'Renewal action label missing');
    file_put_contents($root . '/status.txt', 'denied');
    [$body] = request_page('13');
    check(strpos($body, 'notice-error') !== false && strpos($body, 'role="alert"') !== false && strpos($body, 'sign-in was cancelled') !== false, 'Cancelled login feedback missing');
    check(strpos($body, '<strong>Tesla sign-in successful.') === false, 'Failed login shown as successful');
    file_put_contents($root . '/status.txt', 'empty');
    [$body] = request_page('13');
    check(strpos($body, 'but no vehicles were authorized') !== false && strpos($body, 'No credentials were saved.') !== false, 'Empty vehicle list feedback missing');
    file_put_contents($root . '/status.txt', 'pending');
    [$body] = request_page('13');
    check(strpos($body, 'Login is pending.') !== false, 'Pending login feedback missing');
    file_put_contents($root . '/status.txt', 'ready');
    foreach (['ZMQ', 'WS', 'KAFKA'] as $mode) {
        file_put_contents($root . '/mode.txt', $mode);
        foreach ([-1, 13, null] as $vehicleId) {
            [$body, $headers] = request_page($vehicleId, null, 'password.php');
            check(strpos($headers, '200 OK') !== false, 'Credentials page failed');
            check((strpos($body, 'Local Telemetry') !== false) === ($mode === 'ZMQ'), 'Wrong Local Telemetry visibility: ' . $mode);
            check((strpos($body, 'password_local.php') !== false) === ($mode === 'ZMQ'), 'Hidden local link remains in HTML: ' . $mode);
        }
        if ($mode !== 'ZMQ') {
            [$body, $headers] = request_page(-1);
            check(strpos($headers, '303 See Other') !== false && strpos($headers, 'Location: password.php') !== false, 'Direct local URL must be disabled: ' . $mode);
            check(strpos($body, 'Local Telemetry') === false, 'Disabled local page leaked markup');
        }
    }
    file_put_contents($root . '/mode.txt', 'ZMQ');
    [$body, $headers] = request_page('invalid');
    check(strpos($headers, '400 Bad Request') !== false, 'Invalid vehicle ID accepted');
    echo "PHP smoke passed: status feedback, ZMQ-only links/buttons/direct page, session, CSRF, redirects, multiple vehicles and preserved settings\n";
} finally {
    proc_terminate($server);
    proc_close($server);
    unlink($root . '/password_local.php');
    unlink($root . '/tools.php');
    foreach (['localfleet.php', 'password.php', 'language.php', 'menu.php', 'mode.txt', 'status.txt'] as $name) unlink($root . '/' . $name);
    rmdir($root);
}
