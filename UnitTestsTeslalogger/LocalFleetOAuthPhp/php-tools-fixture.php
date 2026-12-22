<?php
// Only for the isolated PHP smoke test; never install as admin/tools.php.
function GetRequestProtocol() { return 'http'; }
function GetTeslaloggerURL($path) {
    $mode = trim(@file_get_contents(__DIR__ . '/mode.txt') ?: 'ZMQ');
    $status = trim(@file_get_contents(__DIR__ . '/status.txt') ?: 'ready');
    $responses = [
        'localfleet/mode' => ['enabled' => $mode === 'ZMQ'],
        'localfleet/config' => ['enabled' => true],
        'localfleet/start' => ['handle' => 'private-test-handle', 'url' => 'https://auth.tesla.com/oauth2/v3/authorize?state=test-state'],
        'localfleet/status' => ['ready' => true, 'vehicles' => [
            ['Vin' => 'TEST0000000000001', 'Name' => 'One <script>'],
            ['Vin' => 'TEST0000000000002', 'Name' => 'Two']
        ], 'keyUrl' => 'https://www.tesla.com/_ak/fleet.example.com'],
        'localfleet/save' => ['id' => 13, 'restarted' => true],
        'getallcars' => [['id' => 13, 'vin' => 'TEST0000000000001', 'freesuc' => 1,
            'tesla_name' => '', 'tesla_carid' => 1, 'display_name' => 'Test car', 'tasker_hash' => 'test-tasker',
            'model_name' => 'Test model', 'access_type' => 'OWNER', 'inactive' => 0, 'car_type' => '',
            'SupportedByFleetTelemetry' => 0, 'fleetAPI' => 0, 'virtualkey' => 0]]
    ];
    if ($status === 'denied') $responses['localfleet/status'] = ['error' => 'Tesla sign-in was cancelled. No credentials were saved. Please try again.'];
    if ($status === 'empty') $responses['localfleet/status']['vehicles'] = [];
    if ($status === 'pending') $responses['localfleet/status']['ready'] = false;
    return 'data://text/plain;base64,' . base64_encode(json_encode($responses[$path]));
}
