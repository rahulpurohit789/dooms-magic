import XCTest
@testable import DoomsMagic

final class Replies: XCTestCase {
    func testFollowUpsPreserveContentAndEarlierEdits() throws {
        let reply = Reply(text: "Yes, I can hear you")
        let red = reply.styled(try XCTUnwrap(reply.edit("Can you actually write that in red?")?.style))
        let large = red.styled(try XCTUnwrap(red.edit("Can you make it way bigger?")?.style))
        XCTAssertEqual(large.text, reply.text)
        XCTAssertEqual(large.style.ink, 0xff334f)
        XCTAssertEqual(large.style.size, 3)
        XCTAssertEqual(large.reveal, red.reveal)
        XCTAssertTrue(large.edit("Okay, nice. Um, get rid of that.")?.dismiss == true)
        XCTAssertNil(reply.edit("Don't make it bigger"))
        XCTAssertNil(reply.edit("Make the chart bigger"))
        XCTAssertNil(reply.edit("Write that in red and send the email"))
    }

    func testStyledResponseAndContext() throws {
        let client = try Client(Settings(provider: .custom), key: "")
        let response = ##"{"action":"done","message":"Ready","style":{"color":"#77eecc","scale":12,"bold":true}}"##
        let action = try client.decode(Data(response.utf8))
        let bubble = Reply(text: try XCTUnwrap(action.message)).styled(try XCTUnwrap(action.style))
        XCTAssertEqual(bubble.style.size, 4)
        XCTAssertEqual(bubble.style.ink, 0x77eecc)
        XCTAssertEqual(bubble.style.bold, true)
        let prompt = try Client.instruction(prompt: "Underline this", previous: [], history: [], control: false, reply: bubble)
        XCTAssertTrue(prompt.contains("Ready"))
        XCTAssertTrue(prompt.contains("#77eecc"))
        XCTAssertEqual(bubble.styled(ReplyStyle(color: "invalid", scale: -1)).style.size, 0.75)
        XCTAssertEqual(bubble.styled(ReplyStyle(color: "black")).style.ink, 0xffffff)
    }

    func testSpeechRequestContainsOnlyReplyAndModel() throws {
        let provider = try ElevenLabs(key: "fixture")
        let settings = VoiceSettings(enabled: true, voiceID: "sample_voice")
        let request = try provider.speechRequest("Ready", settings: settings)
        XCTAssertEqual(request.url?.absoluteString, "https://api.elevenlabs.io/v1/text-to-speech/sample_voice?output_format=mp3_44100_128")
        XCTAssertEqual(request.httpMethod, "POST")
        XCTAssertEqual(request.value(forHTTPHeaderField: "xi-api-key"), "fixture")
        let body = try JSONDecoder().decode([String: String].self, from: XCTUnwrap(request.httpBody))
        XCTAssertEqual(body, ["text": "Ready", "model_id": "eleven_flash_v2_5"])
        XCTAssertThrowsError(try ElevenLabs(key: ""))
        XCTAssertThrowsError(try provider.speechRequest("Hi", settings: VoiceSettings(voiceID: "../other")))
    }

    func testVoiceListAndAudioTransport() async throws {
        let config = URLSessionConfiguration.ephemeral
        config.protocolClasses = [VoiceFixture.self]
        let provider = try ElevenLabs(key: "fixture", session: URLSession(configuration: config))
        let voices = try await provider.voices()
        XCTAssertEqual(voices.map(\.id), ["a", "b"])
        let data = try await provider.audio("Ready", settings: VoiceSettings(voiceID: "a"))
        XCTAssertEqual(data, Data("audio fixture".utf8))
        do {
            _ = try await provider.audio("Ready", settings: VoiceSettings(voiceID: "unknown"))
            XCTFail("Expected an unavailable voice error")
        } catch {
            XCTAssertTrue(error.localizedDescription.contains("voice ID"))
        }
    }
}

private final class VoiceFixture: URLProtocol {
    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }

    override func startLoading() {
        XCTAssertEqual(request.value(forHTTPHeaderField: "xi-api-key"), "fixture")
        let url = request.url!
        var status = 200
        let body: String
        switch url.path {
        case "/v2/voices":
            body = url.query?.contains("next_page_token=more") == true
                ? #"{"voices":[{"name":"A","voice_id":"a"}]}"#
                : #"{"voices":[{"name":"B","voice_id":"b"}],"next_page_token":"more"}"#
        case "/v1/text-to-speech/a": body = "audio fixture"
        default:
            status = 404
            body = ""
        }
        let response = HTTPURLResponse(url: url, statusCode: status, httpVersion: nil, headerFields: nil)!
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: Data(body.utf8))
        client?.urlProtocolDidFinishLoading(self)
    }

    override func stopLoading() {}
}
