<?php
require_once 'localfleet.php';
if (!localTelemetryEnabled()) {
    header('Location: password.php', true, 303);
    exit;
}
header('Cache-Control: no-store');
session_start(['cookie_httponly' => true, 'cookie_samesite' => 'Lax',
    'cookie_secure' => !empty($_SERVER['HTTPS']) && $_SERVER['HTTPS'] !== 'off']);
$_SESSION['telemetry_config_csrf'] ??= bin2hex(random_bytes(32));
$csrf = $_SESSION['telemetry_config_csrf'];
session_write_close();
$id = filter_input(INPUT_GET, 'id', FILTER_VALIDATE_INT, ['options' => ['min_range' => 1]]);
if (!$id) {
    header('Location: password.php', true, 303);
    exit;
}
function telemetry_escape($value) {
    return htmlspecialchars((string)$value, ENT_QUOTES | ENT_SUBSTITUTE, 'UTF-8');
}
function telemetry_request($id, $action, $fields = null) {
    $key = getenv('FleetTelemetryAdminKey');
    if (!$key || preg_match('/[\r\n]/', $key)) {
        return ['error' => 'Set FleetTelemetryAdminKey on the admin web server and TeslaLogger.'];
    }
    $context = stream_context_create(['http' => [
        'method' => 'POST', 'timeout' => 30, 'ignore_errors' => true, 'follow_location' => 0,
        'header' => "Content-Type: application/json\r\nX-Fleet-Telemetry-Admin: " . $key,
        'content' => json_encode(['id' => $id, 'action' => $action, 'fields' => $fields], JSON_THROW_ON_ERROR)
    ]]);
    $raw = @file_get_contents(GetTeslaloggerURL('localfleet/telemetry'), false, $context);
    $result = $raw === false ? null : json_decode($raw, true);
    return is_array($result) ? $result : ['error' => 'TeslaLogger did not return a result. Check status before retrying a send.'];
}
if ($_SERVER['REQUEST_METHOD'] === 'POST') {
    header('Content-Type: application/json; charset=utf-8');
    try {
        $raw = file_get_contents('php://input', false, null, 0, 65537);
        if (strlen($raw) > 65536) throw new RuntimeException();
        $body = json_decode($raw, false, 32, JSON_THROW_ON_ERROR);
        if (!is_string($body->csrf ?? null) || !hash_equals($csrf, $body->csrf)) {
            http_response_code(403);
            echo json_encode(['error' => 'Session expired. Reload the page.']);
            exit;
        }
        $action = $body->action ?? '';
        if (!in_array($action, ['save', 'preview', 'send', 'status', 'refresh_catalog'], true)) throw new RuntimeException();
        echo json_encode(telemetry_request($id, $action, $body->fields ?? null), JSON_THROW_ON_ERROR);
    } catch (Throwable $e) {
        http_response_code(400);
        echo json_encode(['error' => 'Invalid telemetry request.']);
    }
    exit;
}
$data = telemetry_request($id, 'load');
?>
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<link rel="apple-touch-icon" href="img/apple-touch-icon.png">
<link rel="stylesheet" href="static/teslalogger_style.css?v=5">
<link rel="stylesheet" href="static/genericons.css?ver=3.0.3" type="text/css" media="all">
<script src="static/jquery/jquery-1.12.4.js"></script>
<title>Telemetry Config – TeslaLogger</title>
<style>
.telemetry-config { max-width: 1036px; margin: 1em auto; padding: 0 1em; }
.telemetry-config .field-table { overflow-x: auto; }
.telemetry-config th, .telemetry-config td { padding: .45em .65em; text-align: left; }
.telemetry-config th { white-space: nowrap; }
.telemetry-config input[type=number] { width: 7em; }
.telemetry-config button, .telemetry-config label { margin: .35em .45em .35em 0; }
.telemetry-config pre { white-space: pre-wrap; overflow-wrap: anywhere; }
.telemetry-config .notice { padding: .75em; border-left: 4px solid; color: #17212b; }
.telemetry-config .notice-info { background: #fff4d6; border-color: #9c6c00; }
.telemetry-config .notice-success { background: #e7f5e9; border-color: #287d3c; }
.telemetry-config .notice-error { background: #fde9e7; border-color: #b3261e; }
.telemetry-config [hidden] { display: none; }
</style>
</head>
<body>
<?php
require_once 'menu.php';
menu('Credentials');
?>
<main id="content" class="telemetry-config">
<p><a href="password.php">Back to vehicles</a></p>
<h1>Telemetry Config</h1>
<?php if (isset($data['error'])): ?>
<p class="notice notice-error" role="alert"><?= telemetry_escape($data['error']) ?></p><p><a class="button" href="telemetry_config.php?id=<?= (int)$id ?>">Retry</a></p>
<?php else: ?>
<p>Vehicle <?= telemetry_escape($data['vin']) ?> · Server <?= telemetry_escape($data['hostname'] ?? 'not configured') ?></p>
<?php if (!$data['configured']): ?><p class="notice notice-info">Set the public telemetry hostname, port and CA file on TeslaLogger before sending.</p><?php endif ?>
<?php if ($data['pairingUrl']): ?>
<p>If needed, <a href="<?= telemetry_escape($data['pairingUrl']) ?>">pair the virtual key in the Tesla app</a> before sending.</p>
<?php endif ?>
<p id="last-accepted"></p>
<?php if (!empty($data['missingRecommended'])): ?>
<p class="notice notice-info">Recommended fields unavailable in the catalog: <?= telemetry_escape(implode(', ', $data['missingRecommended'])) ?></p>
<?php endif ?>
<?php if (!empty($data['unavailableDraft'])): ?>
<p class="notice notice-info">These draft fields are unavailable and will be omitted when saving or sending: <?= telemetry_escape(implode(', ', $data['unavailableDraft'])) ?></p>
<?php endif ?>
<label>Search fields <input id="search" type="search"></label>
<label><input id="active-only" type="checkbox"> Enabled fields only</label>
<div id="actions">
<button data-action="refresh_catalog">Update field catalog</button>
<button id="recommended">Recommended settings</button>
<button data-action="save">Save draft</button>
<button data-action="preview">Show JSON</button>
<button data-action="send">Send configuration</button>
<button data-action="status">Check vehicle status</button>
</div>
<p id="message" class="notice" role="status" hidden></p>
<pre id="preview" hidden></pre>
<div class="field-table"><table>
<thead><tr><th>Enabled</th><th>Field</th><th>Interval (s)</th><th>Resend interval (s)</th><th>Minimum change</th></tr></thead>
<tbody id="fields"></tbody>
</table></div>
<script>
'use strict';
const config = <?= json_encode($data, JSON_HEX_TAG | JSON_HEX_AMP | JSON_HEX_APOS | JSON_HEX_QUOT | JSON_THROW_ON_ERROR) ?>;
const csrf = <?= json_encode($csrf) ?>;
const byId = id => document.getElementById(id);
const options = ['interval_seconds', 'resend_interval_seconds', 'minimum_delta'];
const rows = new Map();
const controls = byId('actions').querySelectorAll('button');

for (const field of config.catalog.map(field => field.name).sort()) {
    const row = byId('fields').insertRow();
    const enabled = document.createElement('input');
    enabled.type = 'checkbox';
    enabled.setAttribute('aria-label', 'Enable ' + field);
    row.insertCell().append(enabled);
    row.insertCell().textContent = field;
    const inputs = options.map((option, index) => {
        const input = document.createElement('input');
        input.type = 'number';
        input.step = index === 2 ? 'any' : '1';
        input.min = index === 2 ? '0' : '1';
        input.setAttribute('aria-label', field + ' ' + option);
        row.insertCell().append(input);
        return input;
    });
    rows.set(field, {row, enabled, inputs});
    enabled.addEventListener('change', filter);
}

function filter() {
    const term = byId('search').value.trim().toLowerCase();
    for (const [field, entry] of rows) {
        entry.row.hidden = !field.toLowerCase().includes(term) ||
            (byId('active-only').checked && !entry.enabled.checked);
        for (const input of entry.inputs) input.disabled = !entry.enabled.checked;
    }
}

function apply(fields) {
    for (const [field, entry] of rows) {
        const settings = Object.hasOwn(fields, field) ? fields[field] : null;
        entry.enabled.checked = settings !== null;
        entry.inputs.forEach((input, index) => {
            input.value = settings?.[options[index]] ?? (index === 0 ? 30 : '');
        });
    }
    filter();
}

function collect() {
    const fields = {};
    for (const [field, entry] of rows) {
        if (!entry.enabled.checked) continue;
        const values = {};
        entry.inputs.forEach((input, index) => {
            if (index > 0 && input.value === '' && !input.validity.badInput) return;
            if (!input.validity.valid || !Number.isFinite(input.valueAsNumber) || input.valueAsNumber <= 0) {
                throw new Error('Check ' + field + ' ' + options[index] + '.');
            }
            values[options[index]] = input.valueAsNumber;
        });
        fields[field] = values;
    }
    return fields;
}

function lastAccepted(record) {
    byId('last-accepted').textContent = record?.atUtc
        ? 'Last accepted by Tesla: ' + new Date(record.atUtc).toLocaleString()
        : 'No accepted configuration recorded in TeslaLogger.';
}

function showMessage(text, type = 'info') {
    const message = byId('message');
    message.className = 'notice notice-' + type;
    message.textContent = text;
    message.hidden = !text;
}

async function action(name) {
    const preview = byId('preview');
    preview.hidden = true;
    controls.forEach(button => button.disabled = true);
    try {
        const fields = ['status', 'refresh_catalog'].includes(name) ? null : collect();
        showMessage('Working…');
        const response = await fetch(location.href, {
            method: 'POST', headers: {'Content-Type': 'application/json'},
            body: JSON.stringify({csrf, action: name, fields})
        });
        const result = await response.json();
        if (!response.ok || result.error) throw new Error(result.error || 'Request failed.');
        showMessage(result.status || '', name === 'status' && !result.status?.startsWith('Applied') ? 'info' : 'success');
        if (name === 'refresh_catalog') {
            location.reload();
            return;
        }
        lastAccepted(result.lastAccepted);
        if (result.preview) {
            preview.textContent = JSON.stringify(result.preview, null, 2);
            preview.hidden = false;
        }
    } catch (error) {
        showMessage(error.message, 'error');
    } finally {
        controls.forEach(button => button.disabled = !config.configured &&
            ['preview', 'send'].includes(button.dataset.action));
    }
}
byId('search').addEventListener('input', filter);
byId('active-only').addEventListener('change', filter);
byId('recommended').addEventListener('click', () => {
    apply(config.recommended);
    byId('preview').hidden = true;
    showMessage('Recommended settings loaded. Save the draft or send the configuration.');
});
for (const button of controls) {
    if (!button.dataset.action) continue;
    button.disabled = !config.configured && ['preview', 'send'].includes(button.dataset.action);
    button.addEventListener('click', () => {
        if (button.dataset.action === 'refresh_catalog' &&
            !confirm('Update the catalog from Tesla GitHub and reload this page? Save any draft edits first.')) return;
        action(button.dataset.action);
    });
}
apply(config.draft);
lastAccepted(config.lastAccepted);
</script>
<?php endif ?>
</main>
</body>
</html>
