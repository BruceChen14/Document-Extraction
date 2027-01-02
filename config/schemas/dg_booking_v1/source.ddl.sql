-- Assumed Draft Table DDL for DG (Dangerous Goods) Bookings
-- Will be replaced with official company DDL in Phase V2-6.

CREATE TABLE IF NOT EXISTS dg_bookings (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    booking_no TEXT NOT NULL,
    shipper_name TEXT NOT NULL,
    emergency_contact TEXT NOT NULL,
    pol_unlocode TEXT NULL,
    pol_raw TEXT NULL,
    pod_unlocode TEXT NULL,
    pod_raw TEXT NULL,
    data_source TEXT NULL,
    create_user TEXT NULL,
    created_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS dg_booking_items (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    booking_id INTEGER NOT NULL REFERENCES dg_bookings(id),
    line_no INTEGER NOT NULL,
    un_number TEXT NOT NULL,
    imdg_class TEXT NOT NULL,
    proper_shipping_name TEXT NOT NULL,
    packing_group TEXT NULL,
    flash_point_c REAL NULL,
    flash_point_raw TEXT NULL,
    gross_weight_kg REAL NULL,
    gross_weight_raw TEXT NULL,
    net_weight_kg REAL NULL,
    net_weight_raw TEXT NULL
);
