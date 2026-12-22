<?php
require_once 'tools.php';
require_once 'localfleet.php';
if (!localTelemetryEnabled()) {
    header('Location: password.php', true, 303);
    exit;
}
// This page must have the same access protection as the other admin pages.
ini_set('session.use_strict_mode', '1');
session_set_cookie_params(['httponly' => true, 'samesite' => 'Lax', 'secure' => GetRequestProtocol() === 'https']);
session_start();
header('Cache-Control: no-store');
header('Referrer-Policy: no-referrer');
$id = filter_input(INPUT_GET, 'id', FILTER_VALIDATE_INT);
if ($id === null || $id === false || ($id !== -1 && $id < 1)) {
    http_response_code(400);
    exit('Invalid vehicle ID');
}
if (!isset($_SESSION['localfleet_csrf'])) $_SESSION['localfleet_csrf'] = bin2hex(random_bytes(32));
function fleet_request($action, $body) {
    $data = json_encode($body);
    $context = stream_context_create(['http' => [
        'method' => 'POST', 'header' => "Content-Type: application/json\r\n",
        'content' => $data, 'timeout' => 75, 'ignore_errors' => true
    ]]);
    $raw = @file_get_contents(GetTeslaloggerURL('localfleet/' . $action), false, $context);
    $result = $raw === false ? null : json_decode($raw, true);
    if (!is_array($result)) throw new RuntimeException('TeslaLogger is unavailable.');
    if (isset($result['error'])) throw new RuntimeException($result['error']);
    return $result;
}
$error = ''; $status = null; $freeSupercharging = false; $existingVin = '';
try {
    fleet_request('config', (object)[]);
    if ($id > 0) {
        $cars = json_decode(@file_get_contents(GetTeslaloggerURL('getallcars')), true);
        if (is_array($cars)) foreach ($cars as $car) {
            if ((int)$car['id'] === $id) {
                $freeSupercharging = !empty($car['freesuc']);
                $existingVin = $car['vin'] ?? '';
            }
        }
    }
    if ($_SERVER['REQUEST_METHOD'] === 'POST') {
        if (!is_string($_POST['csrf'] ?? null) || !hash_equals($_SESSION['localfleet_csrf'], $_POST['csrf'])) {
            throw new RuntimeException('Page expired. Reload and try again.');
        }
        if (($_POST['action'] ?? '') === 'login') {
            session_regenerate_id(true);
            $start = fleet_request('start', ['id' => $id]);
            $_SESSION['localfleet'][$id] = $start['handle'];
            header('Location: ' . $start['url'], true, 303);
            exit;
        }
        if (($_POST['action'] ?? '') === 'save') {
            $saved = fleet_request('save', ['id' => $id, 'handle' => $_SESSION['localfleet'][$id] ?? '',
                'vin' => $_POST['vin'] ?? '', 'freesuc' => isset($_POST['freesuc'])]);
            unset($_SESSION['localfleet'][$id]);
            $confirmation = $id > 0 ? 'New credentials saved for VIN ' . ($_POST['vin'] ?? '') . '. '
                : 'Vehicle saved. New credentials stored. ';
            $_SESSION['localfleet_saved'] = $confirmation . (!empty($saved['restarted'])
                ? 'TeslaLogger was asked to reload this vehicle.'
                : 'Restart TeslaLogger to activate the credentials.');
            header('Location: password_local.php?id=' . (int)$saved['id'], true, 303);
            exit;
        }
    }
    if (isset($_SESSION['localfleet'][$id])) {
        $status = fleet_request('status', ['id' => $id, 'handle' => $_SESSION['localfleet'][$id]]);
    }
} catch (Throwable $ex) {
    $error = $ex->getMessage();
    // Keep the vehicle selector available after a rejected save for retry.
    if (isset($_SESSION['localfleet'][$id]) && $status === null) {
        try { $status = fleet_request('status', ['id' => $id, 'handle' => $_SESSION['localfleet'][$id]]); }
        catch (Throwable $ignored) { }
    }
}
function local_escape($value) { return htmlspecialchars((string)$value, ENT_QUOTES, 'UTF-8'); }
$message = $_SESSION['localfleet_saved'] ?? '';
unset($_SESSION['localfleet_saved']);
?>
<!DOCTYPE html>
<html lang="en">
<head>
    <meta charset="utf-8">
    <meta name="viewport" content="width=device-width, initial-scale=1">
    <title>Local Telemetry – TeslaLogger</title>
    <link rel="stylesheet" href="static/teslalogger_style.css?v=4">
    <style>
        .notice { margin: 1em 0; padding: 1em; border-left: 4px solid; color: #17212b; }
        .notice-success { background: #e7f5e9; border-color: #287d3c; }
        .notice-error { background: #fde9e7; border-color: #b3261e; }
        .notice-info { background: #fff4d6; border-color: #9c6c00; }
    </style>
</head>
<body><main style="max-width:900px;margin:2em auto;padding:1em">
    <h1>Local Telemetry</h1>
    <?php if ($message && $id > 0): ?>
    <p><a href="telemetry_config.php?id=<?= (int)$id ?>">Continue to Telemetry Config</a></p>
    <?php endif ?>
    <p><a href="password.php">Back to vehicles</a> · <a href="password_local.php?id=-1">Add another vehicle</a></p>
    <?php if ($message): ?><div class="notice notice-success" role="status"><?= local_escape($message) ?></div><?php endif ?>
    <?php if ($error): ?><div class="notice notice-error" role="alert"><strong><?= ($_POST['action'] ?? '') === 'save' ? 'Credentials were not saved.' : 'Tesla sign-in was not completed.' ?></strong><br><?= local_escape($error) ?></div><?php endif ?>
    <?php if (!$error && $status && !empty($status['ready']) && !empty($status['vehicles'])): ?>
        <div class="notice notice-success" role="status"><strong>Tesla sign-in successful.</strong><br>Select your vehicle and <?= $id > 0 ? 'apply the new credentials' : 'save it' ?> below. The new credentials have not been saved yet.</div>
    <?php endif ?>
    <p><?= $id === -1 ? 'Add a vehicle from your Tesla account.' : 'Renew authorization for this vehicle. Select its VIN after signing in.' ?></p>
    <?php if ($existingVin): ?><p>VIN: <?= local_escape($existingVin) ?></p><?php endif ?>
    <form method="post">
        <input type="hidden" name="csrf" value="<?= local_escape($_SESSION['localfleet_csrf']) ?>">
        <button name="action" value="login">Sign in with Tesla</button>
    </form>
    <?php if ($status && empty($status['ready'])): ?>
        <div class="notice notice-info" role="status">Login is pending. Complete the Tesla login, then <a href="password_local.php?id=<?= (int)$id ?>">refresh this page</a>.</div>
    <?php endif ?>
    <?php if ($status && !empty($status['ready'])): ?>
        <?php if (empty($status['vehicles'])): ?><div class="notice notice-info" role="status">Tesla sign-in successful, but no vehicles were authorized. Check the Tesla app permissions and sign in again. No credentials were saved.</div>
        <?php else: ?>
        <form method="post">
            <input type="hidden" name="csrf" value="<?= local_escape($_SESSION['localfleet_csrf']) ?>">
            <p><label>Vehicle <select name="vin" required>
                <option value="">Please select</option>
                <?php foreach ($status['vehicles'] as $vehicle): ?>
                <option value="<?= local_escape($vehicle['Vin']) ?>" <?= $existingVin === $vehicle['Vin'] ? 'selected' : '' ?>><?= local_escape($vehicle['Name'] . ' / VIN: ' . $vehicle['Vin']) ?></option>
                <?php endforeach ?>
            </select></label></p>
            <p><label><input type="checkbox" name="freesuc" <?= $freeSupercharging ? 'checked' : '' ?>> Free Supercharging</label></p>
            <button name="action" value="save"><?= $id > 0 ? 'Apply new credentials' : 'Save selected vehicle' ?></button>
        </form>
        <?php endif ?>
        <p><a href="<?= local_escape($status['keyUrl']) ?>" target="_blank" rel="noopener noreferrer">Pair this application's virtual key in the Tesla app</a></p>
        <p>To add another vehicle, start a new login for that vehicle.</p>
    <?php endif ?>
</main></body></html>
