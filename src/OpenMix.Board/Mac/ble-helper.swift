// OpenMix macOS Bluetooth LE bridge.
//
// A small CoreBluetooth helper app for OpenMix.Board's DropMixBoard.Mac.cs. The C# side listens on a Unix domain
// socket, launches this helper as ble-helper.app (so macOS attributes Bluetooth permission to the helper's own
// Info.plist, however OpenMix was started) and exchanges one JSON object per line:
//
//   -> {"cmd":"scan","timeout":15,"rssiThreshold":-60,"ignoreRssi":false}
//   <- {"event":"scan_out_of_range","rssi":-75,"name":"DropMix ..."}
//   <- {"event":"found","id":"<peripheral-uuid>","name":"DropMix ...","rssi":-52} | {"event":"scan_timeout"} | {"event":"scan_failed","error":"..."}
//   -> {"cmd":"connect","id":"<peripheral-uuid>"}
//   <- {"event":"notify","char":"data_tx","hex":"81..."}
//   <- {"event":"connected","id":"...","name":"...","firmware":"...","chars":{"req_op":8,...}} | {"event":"connect_failed","error":"..."}
//   <- {"event":"disconnected","id":"...","error":"..."}
//   -> {"cmd":"write","id":7,"char":"req_op","hex":"A39F..."}   -> {"event":"write_done","id":7,"ok":true} | {"event":"write_done","id":7,"ok":false,"error":"..."}
//   -> {"cmd":"read","id":8,"char":"battery"}                    -> {"event":"read_done","id":8,"ok":true,"hex":"64"}
//   -> {"cmd":"disconnect"}        -> {"cmd":"quit"} (or socket closed = quit)
// {"event":"log","msg":"..."} carries driver log lines. The C# side owns scan/connect timeouts and reconnects.

import Foundation
import CoreBluetooth

let cardServiceUUID = CBUUID(string: "0001CFD4-2730-4BB8-B160-502596E4C2FE")
let batteryServiceUUID = CBUUID(string: "180F")
let deviceInfoServiceUUID = CBUUID(string: "180A")
let batteryLevelUUID = CBUUID(string: "2A19")
let firmwareRevisionUUID = CBUUID(string: "2A26")
let namePrefix = "dropmix"   // matches "DropMix <serial>" boards and "Dropmix OTA"

let cardChars: [(name: String, uuid: CBUUID)] = [
    ("req_op", CBUUID(string: "0002CFD4-2730-4BB8-B160-502596E4C2FE")),
    ("data_tx", CBUUID(string: "0003CFD4-2730-4BB8-B160-502596E4C2FE")),
    ("op_sts", CBUUID(string: "0004CFD4-2730-4BB8-B160-502596E4C2FE")),
    ("btn_sts", CBUUID(string: "0005CFD4-2730-4BB8-B160-502596E4C2FE")),
    ("imd_led", CBUUID(string: "0006CFD4-2730-4BB8-B160-502596E4C2FE")),
    ("led_brt_seq", CBUUID(string: "0007CFD4-2730-4BB8-B160-502596E4C2FE")),
    ("led_time", CBUUID(string: "0008CFD4-2730-4BB8-B160-502596E4C2FE")),
]
let cardCharNameByUUID: [CBUUID: String] = Dictionary(uniqueKeysWithValues: cardChars.map { ($0.uuid, $0.name) })
let notifyChars: Set<String> = ["data_tx", "op_sts", "btn_sts"]

func hexString(_ data: Data) -> String { data.map { String(format: "%02X", $0) }.joined() }

func dataFromHex(_ hex: String) -> Data? {
    func nibble(_ c: UInt8) -> UInt8? {
        switch c {
        case 48...57: return c - 48
        case 65...70: return c - 55
        case 97...102: return c - 87
        default: return nil
        }
    }
    let bytes = Array(hex.utf8)
    guard bytes.count % 2 == 0 else { return nil }
    var out = Data(capacity: bytes.count / 2)
    var i = 0
    while i < bytes.count {
        guard let hi = nibble(bytes[i]), let lo = nibble(bytes[i + 1]) else { return nil }
        out.append(hi << 4 | lo)
        i += 2
    }
    return out
}

func stateText(_ s: CBManagerState) -> String {
    switch s {
    case .poweredOff: return "Bluetooth is off"
    case .unauthorized: return "Bluetooth permission was denied"
    case .unsupported: return "Bluetooth LE is not supported on this Mac"
    default: return "Bluetooth is not ready yet"
    }
}

final class BleHelper: NSObject, CBCentralManagerDelegate, CBPeripheralDelegate {
    var channel: FileHandle?
    var central: CBCentralManager?

    // scanning
    var scanning = false
    var scanTimer: DispatchWorkItem?
    var scanRssiThreshold = -60
    var scanIgnoreRssi = false
    var lastOutOfRange: [String: Int] = [:]
    var peripherals: [String: CBPeripheral] = [:]
    var advNames: [String: String] = [:]

    // connection
    var current: CBPeripheral?
    var currentId = ""
    var connecting = false
    var ready = false
    var servicesPending = 0        // characteristic discoveries still awaited
    var notifiesPending = 0        // setNotifyValue calls still awaited
    var firmwarePending = false    // firmware read still awaited
    var firmware: String?
    var charsByName: [String: CBCharacteristic] = [:]
    var writeQueues: [CBUUID: [(id: Int, data: Data)]] = [:]
    var readIds: [CBUUID: [Int]] = [:]

    // ---------------------------------------------------------------- wire

    func emit(_ obj: [String: Any]) {
        guard let channel = channel, let d = try? JSONSerialization.data(withJSONObject: obj),
              let s = String(data: d, encoding: .utf8) else { return }
        channel.write((s + "\n").data(using: .utf8)!)
    }

    func log(_ msg: String) { emit(["event": "log", "msg": msg]) }

    func shutdown() {
        if let p = current, connecting || ready { central?.cancelPeripheralConnection(p) }
        exit(0)
    }

    // ---------------------------------------------------------------- commands

    func handle(line: String) {
        guard let data = line.data(using: .utf8), let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let cmd = obj["cmd"] as? String else { log("bad command: \(line)"); return }
        switch cmd {
        case "scan": startScan(obj)
        case "connect": startConnect(obj)
        case "write": writeChar(obj)
        case "read": readChar(obj)
        case "disconnect": cancelConnection()
        case "quit": shutdown()
        default: log("unknown command: \(cmd)")
        }
    }

    // ---------------------------------------------------------------- scanning

    func stopScan() {
        scanTimer?.cancel()
        scanTimer = nil
        if scanning { central?.stopScan(); scanning = false }
    }

    func failScan(_ error: String) {
        let wasScanning = scanTimer != nil || scanning
        stopScan()
        if wasScanning { emit(["event": "scan_failed", "error": error]) }
    }

    func startScan(_ args: [String: Any]) {
        stopScan()
        scanRssiThreshold = (args["rssiThreshold"] as? Int) ?? -60
        scanIgnoreRssi = (args["ignoreRssi"] as? Bool) ?? false
        lastOutOfRange.removeAll()
        advNames.removeAll()   // advertisement names cached for this scan only (bounded memory across long sessions)
        let item = DispatchWorkItem { [weak self] in
            guard let self, self.scanTimer != nil else { return }
            self.stopScan()
            self.emit(["event": "scan_timeout"])
        }
        scanTimer = item
        DispatchQueue.main.asyncAfter(deadline: .now() + ((args["timeout"] as? Double) ?? 15.0), execute: item)
        ensureCentral()
        if let c = central {
            if c.state == .poweredOn { beginScan() }
            else if c.state != .unknown { failScan(stateText(c.state)) }   // .unknown = waiting for the TCC prompt
        }
    }

    func beginScan() {
        guard let c = central, c.state == .poweredOn, scanTimer != nil else { return }
        // No service filter: the board is matched by service UUID or name (as the Windows driver does). Duplicates
        // are on so a board heard too weakly can be picked up once it is closer.
        scanning = true
        c.scanForPeripherals(withServices: nil, options: [CBCentralManagerScanOptionAllowDuplicatesKey: true])
    }

    // ---------------------------------------------------------------- connecting

    func ensureCentral() {
        if central == nil {
            central = CBCentralManager(delegate: self, queue: .main, options: [CBCentralManagerOptionShowPowerAlertKey: false])
        }
    }

    func cancelConnection() {
        // Clear the flags first so the disconnect callback stays quiet: the C# side asked for this.
        connecting = false
        ready = false
        if let p = current { central?.cancelPeripheralConnection(p) }
        current = nil
        charsByName.removeAll()
        writeQueues.removeAll()
        readIds.removeAll()
    }

    func failConnect(_ error: String) {
        let wasConnecting = connecting, wasReady = ready
        connecting = false
        ready = false
        if let p = current { central?.cancelPeripheralConnection(p) }
        if wasConnecting { emit(["event": "connect_failed", "error": error]) }
        else if wasReady { emit(["event": "disconnected", "id": currentId, "error": error]) }
    }

    func startConnect(_ args: [String: Any]) {
        guard let id = args["id"] as? String, let p = peripherals[id] else {
            emit(["event": "connect_failed", "error": "unknown peripheral"]); return
        }
        stopScan()
        current = p
        currentId = id
        connecting = true
        ready = false
        servicesPending = 0
        notifiesPending = 0
        firmwarePending = false
        firmware = nil
        charsByName.removeAll()
        writeQueues.removeAll()
        readIds.removeAll()
        p.delegate = self
        ensureCentral()
        if let c = central, c.state == .poweredOn { c.connect(p, options: nil) }
        else { failConnect(stateText(central?.state ?? .unknown)) }
    }

    func checkSetupDone() {
        guard connecting, servicesPending == 0, notifiesPending == 0, !firmwarePending else { return }
        connecting = false
        ready = true
        var props: [String: Int] = [:]
        for (name, ch) in charsByName { props[name] = Int(ch.properties.rawValue) }
        emit(["event": "connected", "id": currentId, "name": current?.name ?? "", "firmware": firmware ?? "", "chars": props])
    }

    // ---------------------------------------------------------------- writes / reads

    func reply(_ event: String, _ id: Int, ok: Bool, error: Error? = nil) {
        var obj: [String: Any] = ["event": event, "id": id, "ok": ok]
        if let error = error { obj["error"] = error.localizedDescription }
        emit(obj)
    }

    func writeChar(_ args: [String: Any]) {
        let id = (args["id"] as? Int) ?? 0
        let name = (args["char"] as? String) ?? ""
        guard let p = current, ready, let ch = charsByName[name] else {
            emit(["event": "write_done", "id": id, "ok": false, "error": "characteristic \(name) is not available"]); return
        }
        guard let hex = args["hex"] as? String, let data = dataFromHex(hex) else {
            emit(["event": "write_done", "id": id, "ok": false, "error": "bad hex payload"]); return
        }
        if ch.properties.contains(.write) {
            var q = writeQueues[ch.uuid] ?? []
            q.append((id, data))
            writeQueues[ch.uuid] = q
            if q.count == 1 { p.writeValue(data, for: ch, type: .withResponse) }
        } else {
            p.writeValue(data, for: ch, type: .withoutResponse)
            reply("write_done", id, ok: true)
        }
    }

    func readChar(_ args: [String: Any]) {
        let id = (args["id"] as? Int) ?? 0
        let name = (args["char"] as? String) ?? ""
        guard let p = current, ready, let ch = charsByName[name] else {
            emit(["event": "read_done", "id": id, "ok": false, "error": "characteristic \(name) is not available"]); return
        }
        var q = readIds[ch.uuid] ?? []
        q.append(id)
        readIds[ch.uuid] = q
        if q.count == 1 { p.readValue(for: ch) }
    }

    // ---------------------------------------------------------------- CBCentralManagerDelegate

    func centralManagerDidUpdateState(_ central: CBCentralManager) {
        switch central.state {
        case .poweredOn:
            if scanTimer != nil && !scanning { beginScan() }
        case .unknown:
            break
        default:
            let text = stateText(central.state)
            if scanTimer != nil || scanning { failScan(text) }
            // Connecting or connected: failConnect emits connect_failed or disconnected (the C# side reconnects).
            if connecting || ready { failConnect(text) }
        }
    }

    func centralManager(_ central: CBCentralManager, didDiscover peripheral: CBPeripheral, advertisementData: [String: Any], rssi RSSI: NSNumber) {
        guard scanTimer != nil, !connecting, !ready else { return }
        let id = peripheral.identifier.uuidString
        let advName = advertisementData[CBAdvertisementDataLocalNameKey] as? String
        let name = (advName?.isEmpty == false ? advName! : (peripheral.name ?? ""))
        if !name.isEmpty { advNames[id] = name }
        let services = (advertisementData[CBAdvertisementDataServiceUUIDsKey] as? [CBUUID]) ?? []
        let overflow = (advertisementData[CBAdvertisementDataOverflowServiceUUIDsKey] as? [CBUUID]) ?? []
        let hasService = (services + overflow).contains(cardServiceUUID)
        let knownName = name.isEmpty ? (advNames[id] ?? "") : name
        guard hasService || knownName.lowercased().hasPrefix(namePrefix) else { return }
        peripherals[id] = peripheral
        let effectiveName = knownName.isEmpty ? "DropMix" : knownName
        let rssi = RSSI.intValue
        if rssi != 127 && !scanIgnoreRssi && rssi < scanRssiThreshold {
            if lastOutOfRange[id] != rssi {
                lastOutOfRange[id] = rssi
                emit(["event": "scan_out_of_range", "rssi": rssi, "name": effectiveName])
            }
            return
        }
        stopScan()
        emit(["event": "found", "id": id, "name": effectiveName, "rssi": rssi])
    }

    func centralManager(_ central: CBCentralManager, didConnect peripheral: CBPeripheral) {
        guard peripheral.identifier.uuidString == currentId else { return }
        log("link connected")
        peripheral.discoverServices([cardServiceUUID, deviceInfoServiceUUID, batteryServiceUUID])
    }

    func centralManager(_ central: CBCentralManager, didFailToConnect peripheral: CBPeripheral, error: Error?) {
        guard peripheral.identifier.uuidString == currentId else { return }
        failConnect(error?.localizedDescription ?? "connection failed")
    }

    func centralManager(_ central: CBCentralManager, didDisconnectPeripheral peripheral: CBPeripheral, error: Error?) {
        guard peripheral.identifier.uuidString == currentId else { return }
        if connecting { failConnect(error?.localizedDescription ?? "disconnected while connecting") }
        else if ready { failConnect(error?.localizedDescription ?? "") }
    }

    // ---------------------------------------------------------------- CBPeripheralDelegate

    func peripheral(_ peripheral: CBPeripheral, didDiscoverServices error: Error?) {
        guard connecting, peripheral.identifier.uuidString == currentId else { return }
        if let error = error { failConnect("service discovery failed: \(error.localizedDescription)"); return }
        let found = peripheral.services ?? []
        guard let card = found.first(where: { $0.uuid == cardServiceUUID }) else { failConnect("card service not found"); return }
        let info = found.first(where: { $0.uuid == deviceInfoServiceUUID })
        let battery = found.first(where: { $0.uuid == batteryServiceUUID })
        servicesPending = 1 + (info == nil ? 0 : 1) + (battery == nil ? 0 : 1)
        peripheral.discoverCharacteristics(cardChars.map { $0.uuid }, for: card)
        if let info = info { peripheral.discoverCharacteristics([firmwareRevisionUUID], for: info) }
        if let battery = battery { peripheral.discoverCharacteristics([batteryLevelUUID], for: battery) }
    }

    func peripheral(_ peripheral: CBPeripheral, didDiscoverCharacteristicsFor service: CBService, error: Error?) {
        guard connecting, peripheral.identifier.uuidString == currentId else { return }
        if let error = error { log("discover characteristics (\(service.uuid.uuidString)) failed: \(error.localizedDescription)") }
        for ch in service.characteristics ?? [] {
            if service.uuid == cardServiceUUID, let name = cardCharNameByUUID[ch.uuid] {
                charsByName[name] = ch
                if notifyChars.contains(name) && (ch.properties.contains(.notify) || ch.properties.contains(.indicate)) {
                    notifiesPending += 1
                    peripheral.setNotifyValue(true, for: ch)
                }
            } else if service.uuid == deviceInfoServiceUUID && ch.uuid == firmwareRevisionUUID {
                charsByName["firmware"] = ch
                firmwarePending = true
                peripheral.readValue(for: ch)
            } else if service.uuid == batteryServiceUUID && ch.uuid == batteryLevelUUID {
                charsByName["battery"] = ch
            }
        }
        servicesPending = max(0, servicesPending - 1)
        guard servicesPending == 0 else { return }
        if error != nil && service.uuid == cardServiceUUID { failConnect("characteristic discovery failed"); return }
        if charsByName["req_op"] == nil || charsByName["data_tx"] == nil || charsByName["op_sts"] == nil {
            failConnect("required characteristics missing"); return
        }
        checkSetupDone()
    }

    func peripheral(_ peripheral: CBPeripheral, didUpdateNotificationStateFor characteristic: CBCharacteristic, error: Error?) {
        guard connecting, peripheral.identifier.uuidString == currentId else { return }
        if let error = error, let name = cardCharNameByUUID[characteristic.uuid] {
            log("subscribe \(name): \(error.localizedDescription)")
        }
        notifiesPending = max(0, notifiesPending - 1)
        checkSetupDone()
    }

    func peripheral(_ peripheral: CBPeripheral, didUpdateValueFor characteristic: CBCharacteristic, error: Error?) {
        guard peripheral.identifier.uuidString == currentId else { return }
        if characteristic.uuid == firmwareRevisionUUID {
            if let error = error { log("read firmware: \(error.localizedDescription)") }
            else if let value = characteristic.value, let s = String(data: value, encoding: .utf8) {
                firmware = s.trimmingCharacters(in: CharacterSet(charactersIn: "\0"))
            }
            firmwarePending = false
            checkSetupDone()
            return
        }
        if characteristic.uuid == batteryLevelUUID {
            var q = readIds[characteristic.uuid] ?? []
            guard !q.isEmpty else { return }
            let id = q.removeFirst()
            readIds[characteristic.uuid] = q
            if let error = error { reply("read_done", id, ok: false, error: error) }
            else { emit(["event": "read_done", "id": id, "ok": true, "hex": hexString(characteristic.value ?? Data())]) }
            if !q.isEmpty { peripheral.readValue(for: characteristic) }
            return
        }
        guard let name = cardCharNameByUUID[characteristic.uuid], notifyChars.contains(name) else { return }
        if let error = error { log("rx \(name) error: \(error.localizedDescription)"); return }
        emit(["event": "notify", "char": name, "hex": hexString(characteristic.value ?? Data())])
    }

    func peripheral(_ peripheral: CBPeripheral, didWriteValueFor characteristic: CBCharacteristic, error: Error?) {
        guard peripheral.identifier.uuidString == currentId else { return }
        var q = writeQueues[characteristic.uuid] ?? []
        guard !q.isEmpty else { return }
        let (id, _) = q.removeFirst()
        writeQueues[characteristic.uuid] = q
        reply("write_done", id, ok: error == nil, error: error)
        // CoreBluetooth allows one outstanding with-response write per characteristic; send the next queued one.
        if let next = q.first { peripheral.writeValue(next.data, for: characteristic, type: .withResponse) }
    }
}

// ---------------------------------------------------------------- main

func connectUnixSocket(_ path: String, timeout: TimeInterval) -> Int32 {
    let pathBytes = Array(path.utf8)
    guard pathBytes.count <= MemoryLayout.size(ofValue: sockaddr_un().sun_path) - 1 else { return -1 }
    let deadline = Date().addingTimeInterval(timeout)
    while true {
        let fd = socket(AF_UNIX, SOCK_STREAM, 0)
        if fd >= 0 {
            var addr = sockaddr_un()
            addr.sun_family = sa_family_t(AF_UNIX)
            addr.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
            withUnsafeMutableBytes(of: &addr.sun_path) { raw in
                for (i, b) in pathBytes.enumerated() { raw[i] = b }
                raw[pathBytes.count] = 0
            }
            let rc = withUnsafePointer(to: &addr) { ptr in
                ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                    connect(fd, $0, socklen_t(MemoryLayout<sockaddr_un>.size))
                }
            }
            if rc == 0 { return fd }
            close(fd)
        }
        if Date() >= deadline { return -1 }
        usleep(50_000)
    }
}

let sockPath = CommandLine.arguments.count >= 2 ? CommandLine.arguments[1] : ""
let sockFd = sockPath.isEmpty ? -1 : connectUnixSocket(sockPath, timeout: 5.0)
guard sockFd >= 0 else {
    FileHandle.standardError.write("usage: ble-helper <socket-path>\n".data(using: .utf8)!)
    exit(2)
}
let channel = FileHandle(fileDescriptor: sockFd, closeOnDealloc: true)
let helper = BleHelper()
helper.channel = channel

// readabilityHandler runs on a background queue; the lock keeps the line buffer safe even if callbacks overlap.
let readLock = NSLock()
var readBuffer = Data()
channel.readabilityHandler = { fh in
    let d = fh.availableData
    if d.isEmpty {
        fh.readabilityHandler = nil
        DispatchQueue.main.async { helper.shutdown() }
        return
    }
    readLock.lock()
    readBuffer.append(d)
    var lines: [String] = []
    while let nl = readBuffer.firstIndex(of: 0x0A) {
        let lineData = readBuffer.subdata(in: readBuffer.startIndex..<nl)
        readBuffer.removeSubrange(readBuffer.startIndex...nl)
        if let line = String(data: lineData, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines), !line.isEmpty {
            lines.append(line)
        }
    }
    readLock.unlock()
    for line in lines { DispatchQueue.main.async { helper.handle(line: line) } }
}

RunLoop.main.run()
