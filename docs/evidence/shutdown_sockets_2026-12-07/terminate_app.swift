import AppKit
let pid = pid_t(CommandLine.arguments[1])!
// Send kAEQuitApplication directly to the PID (same handler as Cmd+Q / Dock Quit:
// -[NSApplication terminate:] -> applicationShouldTerminate).
let target = NSAppleEventDescriptor(processIdentifier: pid)
let ev = NSAppleEventDescriptor(eventClass: AEEventClass(kCoreEventClass), eventID: AEEventID(kAEQuitApplication),
                                targetDescriptor: target, returnID: AEReturnID(kAutoGenerateReturnID),
                                transactionID: AETransactionID(kAnyTransactionID))
do {
    _ = try ev.sendEvent(options: [.noReply], timeout: 5)
    print("sent")
} catch {
    print("error: \(error)")
    exit(1)
}
