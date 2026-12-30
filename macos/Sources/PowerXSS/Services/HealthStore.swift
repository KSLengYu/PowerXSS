import Foundation
import SQLite3

/// Lightweight native SQLite3 persistence for long-term battery capacity, cycle count, and peak temperature history.
public final class HealthStore: @unchecked Sendable {
    private var db: OpaquePointer?
    private let lock = NSLock()
    private var lastRecordedDate: Date?

    public convenience init() {
        let fm = FileManager.default
        guard let appSup = fm.urls(for: .applicationSupportDirectory, in: .userDomainMask).first else {
            self.init(dbURL: nil)
            return
        }
        let dir = appSup.appendingPathComponent("PowerXSS", isDirectory: true)
        try? fm.createDirectory(at: dir, withIntermediateDirectories: true)
        self.init(dbURL: dir.appendingPathComponent("battery_health.sqlite3"))
    }

    internal init(dbURL: URL?) {
        if let dbURL {
            openDB(at: dbURL)
        }
    }

    internal var isDatabaseOpen: Bool {
        lock.lock()
        defer { lock.unlock() }
        return db != nil
    }

    deinit {
        if let db {
            sqlite3_close(db)
        }
    }

    private func openDB(at dbURL: URL) {
        if sqlite3_open(dbURL.path, &db) == SQLITE_OK, let db {
            let sql = """
            CREATE TABLE IF NOT EXISTS health_log (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts REAL NOT NULL,
                cycles INTEGER NOT NULL,
                raw_max_mah INTEGER NOT NULL,
                design_mah INTEGER NOT NULL,
                health_pct REAL NOT NULL,
                max_temp_c REAL NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_health_ts ON health_log(ts DESC);
            """
            sqlite3_exec(db, sql, nil, nil, nil)
        } else if let failedDB = db {
            sqlite3_close(failedDB)
            self.db = nil
        }
    }

    /// Appends a snapshot at most once every 2 hours (or immediately if empty).
    public func recordIfDue(from snap: PowerSnapshot) {
        guard snap.designCapacityMAH > 0, (snap.rawMaxMAH > 0 || snap.nominalMaxMAH > 0) else { return }
        lock.lock()
        defer { lock.unlock() }
        guard let db else { return }

        let now = Date()
        if let last = lastRecordedDate, now.timeIntervalSince(last) < 7200 {
            return
        }

        // Check latest DB timestamp so app restarts don't spam rows
        var checkStmt: OpaquePointer?
        if sqlite3_prepare_v2(db, "SELECT ts FROM health_log ORDER BY ts DESC LIMIT 1;", -1, &checkStmt, nil) == SQLITE_OK {
            if sqlite3_step(checkStmt) == SQLITE_ROW {
                let latestTS = sqlite3_column_double(checkStmt, 0)
                if now.timeIntervalSince1970 - latestTS < 7200 {
                    lastRecordedDate = Date(timeIntervalSince1970: latestTS)
                    sqlite3_finalize(checkStmt)
                    return
                }
            }
            sqlite3_finalize(checkStmt)
        }

        let maxCap = snap.rawMaxMAH > 0 ? snap.rawMaxMAH : snap.nominalMaxMAH
        let insSQL = "INSERT INTO health_log (ts, cycles, raw_max_mah, design_mah, health_pct, max_temp_c) VALUES (?, ?, ?, ?, ?, ?);"
        var stmt: OpaquePointer?
        if sqlite3_prepare_v2(db, insSQL, -1, &stmt, nil) == SQLITE_OK {
            sqlite3_bind_double(stmt, 1, now.timeIntervalSince1970)
            sqlite3_bind_int(stmt, 2, Int32(snap.cycleCount))
            sqlite3_bind_int(stmt, 3, Int32(maxCap))
            sqlite3_bind_int(stmt, 4, Int32(snap.designCapacityMAH))
            sqlite3_bind_double(stmt, 5, snap.healthPercent)
            sqlite3_bind_double(stmt, 6, snap.batteryTempC)
            if sqlite3_step(stmt) == SQLITE_DONE {
                lastRecordedDate = now
            }
            sqlite3_finalize(stmt)
        }
    }

    public func recentRecords(limit: Int = 60) -> [BatteryHealthRecord] {
        lock.lock()
        defer { lock.unlock() }
        guard let db else { return [] }

        let sql = "SELECT id, ts, cycles, raw_max_mah, design_mah, health_pct, max_temp_c FROM health_log ORDER BY ts DESC LIMIT ?;"
        var stmt: OpaquePointer?
        var items: [BatteryHealthRecord] = []
        if sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK {
            sqlite3_bind_int(stmt, 1, Int32(limit))
            while sqlite3_step(stmt) == SQLITE_ROW {
                let id = sqlite3_column_int64(stmt, 0)
                let ts = sqlite3_column_double(stmt, 1)
                let cyc = Int(sqlite3_column_int(stmt, 2))
                let rawMax = Int(sqlite3_column_int(stmt, 3))
                let des = Int(sqlite3_column_int(stmt, 4))
                let pct = sqlite3_column_double(stmt, 5)
                let tmp = sqlite3_column_double(stmt, 6)
                items.append(BatteryHealthRecord(
                    id: id,
                    timestamp: Date(timeIntervalSince1970: ts),
                    cycleCount: cyc,
                    rawMaxMAH: rawMax,
                    designMAH: des,
                    healthPercent: pct,
                    maxTempC: tmp
                ))
            }
            sqlite3_finalize(stmt)
        }
        return items.reversed()
    }
}
