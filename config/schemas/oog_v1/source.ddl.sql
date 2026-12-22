-- Assumed Draft Table DDL for OOG (Out-of-Gauge) Special Cargo Requests
-- Will be replaced with official company DDL in Phase V2-6.

CREATE TABLE IF NOT EXISTS oog_requests (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    booking_no TEXT NOT NULL,
    shipper_name TEXT NOT NULL,
    pol_unlocode TEXT NOT NULL,
    pol_raw TEXT NULL,
    pod_unlocode TEXT NOT NULL,
    pod_raw TEXT NULL,
    commodity_desc TEXT NULL,
    data_source TEXT NULL,
    created_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS oog_items (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    request_id INTEGER NOT NULL REFERENCES oog_requests(id),
    line_no INTEGER NOT NULL,
    equipment_type TEXT NOT NULL,
    cargo_length_cm REAL NOT NULL,
    cargo_length_raw TEXT NULL,
    cargo_width_cm REAL NOT NULL,
    cargo_width_raw TEXT NULL,
    cargo_height_cm REAL NOT NULL,
    cargo_height_raw TEXT NULL,
    cargo_weight_kg REAL NOT NULL,
    cargo_weight_raw TEXT NULL,
    over_height_cm REAL NULL,
    over_height_raw TEXT NULL
);
