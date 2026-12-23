import Foundation

// Only invoke known executables, passing each filename as a separate argument.
enum LocalProcess: String {
    case ffmpeg, whisper = "whisper-cli"

    private var executable: String? {
        ["/opt/homebrew/bin/", "/usr/local/bin/"].map { $0 + rawValue }
            .first(where: FileManager.default.isExecutableFile)
    }

    var isInstalled: Bool { executable != nil }

    func run(_ arguments: [String]) async throws -> Data {
        let task = Process()
        guard let executable else { throw UserIssue("Install \(rawValue) to use this feature.") }
        task.executableURL = URL(fileURLWithPath: executable)
        task.arguments = arguments
        let output = Pipe()
        task.standardOutput = output
        task.standardError = FileHandle.nullDevice
        task.standardInput = FileHandle.nullDevice
        try Task.checkCancellation()
        // Register before launch. A short-lived decoder can exit before its pipe is drained.
        let (completion, signal) = AsyncStream<Int32>.makeStream()
        task.terminationHandler = { process in
            signal.yield(process.terminationStatus)
            signal.finish()
        }
        try task.run()
        return try await withTaskCancellationHandler {
            let data = try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Data, Error>) in
                DispatchQueue.global(qos: .userInitiated).async {
                    continuation.resume(with: Result { try output.fileHandleForReading.readToEnd() ?? Data() })
                }
            }
            var iterator = completion.makeAsyncIterator()
            let result = await iterator.next()
            try Task.checkCancellation()
            guard result == 0 else { throw UserIssue("\(rawValue) could not process the media.") }
            return data
        } onCancel: {
            if task.isRunning { task.terminate() }
        }
    }
}
