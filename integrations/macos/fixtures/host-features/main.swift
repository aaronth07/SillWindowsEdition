import Foundation

let expected = CommandLine.arguments[1] == "-" ? [] : CommandLine.arguments[1].split(separator: ",").map(String.init)
precondition(SillMacFeatures.advertised == expected, "Unexpected Mac build features")

func json<T: Encodable>(_ value: T) throws -> [String: Any] {
    try JSONSerialization.jsonObject(with: JSONEncoder().encode(value)) as! [String: Any]
}

let success = SillMacFeatures.pairingResponse(PairResult(ok: true, proof: "synthetic-proof", macID: "synthetic-host"))
let encodedSuccess = try json(success)
precondition(encodedSuccess["sillMacFeatures"] as? [String] == expected)
precondition(encodedSuccess["proof"] as? String == "synthetic-proof")

var failed = PairResult(ok: false, reason: PairResult.code)
failed.sillMacFeatures = ["untrusted"]
let encodedFailure = try json(SillMacFeatures.pairingResponse(failed))
precondition(encodedFailure["sillMacFeatures"] == nil, "Pairing failures must omit build identification")
precondition(encodedFailure["reason"] as? String == PairResult.code)

let legacyPair = try JSONDecoder().decode(PairResult.self, from: Data("{\"ok\":true}".utf8))
precondition(legacyPair.sillMacFeatures == nil)
var catalog = WindowList(macName: "Synthetic host", windows: [], active: .none)
catalog.sillMacFeatures = SillMacFeatures.advertised
let encodedCatalog = try json(catalog)
precondition(encodedCatalog["sillMacFeatures"] as? [String] == expected)
precondition(encodedCatalog["filesDrag"] == nil, "Build identification must leave file-drag permission separate")
catalog.locked = true
let encodedLocked = try json(catalog)
precondition(encodedLocked["sillMacFeatures"] as? [String] == expected)
precondition(encodedLocked["locked"] as? Bool == true)
let legacyCatalog = try JSONDecoder().decode(WindowList.self,
    from: Data("{\"macName\":\"Synthetic host\",\"windows\":[],\"active\":{\"none\":{}}}".utf8))
precondition(legacyCatalog.sillMacFeatures == nil)
print("PASS Mac build feature encoding, successful pairing, refusal omission, legacy decoding and independent catalog gates")
