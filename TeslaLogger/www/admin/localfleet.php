<?php
require_once 'tools.php';

// Read the effective process mode (including environment overrides). Never infer
// it from PHP's environment or expose links before the backend confirms ZMQ.
function localTelemetryEnabled() {
    static $enabled = null;
    if ($enabled === null) {
        $context = stream_context_create(['http' => ['timeout' => 3, 'ignore_errors' => true]]);
        $raw = @file_get_contents(GetTeslaloggerURL('localfleet/mode'), false, $context);
        $mode = $raw === false ? null : json_decode($raw, true);
        $enabled = is_array($mode) && ($mode['enabled'] ?? false) === true;
    }
    return $enabled;
}
