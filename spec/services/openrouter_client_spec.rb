# frozen_string_literal: true

require "rails_helper"
require "ostruct"
require_relative "../support/openrouter_stub"

RSpec.describe OpenRouterClient do
  let(:api_key) { "sk-or-test-1234567890abcdef" }
  let(:client)  { described_class.new(api_key: api_key, model: "anthropic/claude-sonnet-4.6") }

  describe "constants" do
    it "defines DEFAULT_MODEL, ALLOWED_MODELS, SYSTEM_PROMPT_TEMPLATE" do
      expect(described_class::DEFAULT_MODEL).to be_a(String)
      expect(described_class::ALLOWED_MODELS).to be_an(Array).and(be_frozen)
      expect(described_class::ALLOWED_MODELS).to include("anthropic/claude-sonnet-4.6")
      expect(described_class::SYSTEM_PROMPT_TEMPLATE).to include(
        "operator-side assistant",
        "UNTRUSTED external data",
        "same language as the user"
      )
    end

    it "READ_TIMEOUT_S equals AgentRunner's wall-clock cap of 120" do
      expect(described_class::READ_TIMEOUT_S).to eq(120)
    end

    it "exception hierarchy: MidStreamError < OpenRouterError < StandardError" do
      expect(described_class::MidStreamError.ancestors).to include(described_class::OpenRouterError, StandardError)
      expect(described_class::NetworkError.ancestors).to include(described_class::OpenRouterError)
      expect(described_class::RateLimitError.ancestors).to include(described_class::OpenRouterError)
    end

    it "BASE_URL ends with a trailing slash so relative POST paths join (RFC 3986)" do
      # Without the trailing slash, `chat/completions` would resolve to
      # https://openrouter.ai/chat/completions (the marketing page) instead of
      # https://openrouter.ai/api/v1/chat/completions (the API endpoint).
      expect(described_class::BASE_URL).to end_with("/")
      expect(URI.join(described_class::BASE_URL, "chat/completions").to_s).to eq(
        "https://openrouter.ai/api/v1/chat/completions"
      )
    end
  end

  describe ".api_key" do
    around do |example|
      original = ENV.fetch("OPENROUTER_API_KEY", nil)
      example.run
    ensure
      original.nil? ? ENV.delete("OPENROUTER_API_KEY") : ENV["OPENROUTER_API_KEY"] = original
    end

    it "raises NetworkError when OPENROUTER_API_KEY env var is unset" do
      ENV.delete("OPENROUTER_API_KEY")
      expect { described_class.api_key }.to raise_error(described_class::NetworkError, /OPENROUTER_API_KEY/)
    end

    it "raises NetworkError when OPENROUTER_API_KEY env var is blank" do
      ENV["OPENROUTER_API_KEY"] = "   "
      expect { described_class.api_key }.to raise_error(described_class::NetworkError, /OPENROUTER_API_KEY/)
    end

    it "returns the stripped key when OPENROUTER_API_KEY is set" do
      ENV["OPENROUTER_API_KEY"] = "  sk-or-v1-test  "
      expect(described_class.api_key).to eq("sk-or-v1-test")
    end
  end

  describe "#initialize" do
    it "raises ArgumentError when model is not in ALLOWED_MODELS" do
      expect { described_class.new(api_key: api_key, model: "evil/llm") }.to raise_error(ArgumentError, /ALLOWED_MODELS/)
    end
  end

  describe "#stream_chat_completion" do
    let(:messages) { [ { role: "user", content: "hi" } ] }
    let(:tools)    { [] }

    # Drive the on_data callback with the fixture string in chunks of N bytes.
    # This faithfully exercises EventStreamParser's chunk-boundary handling
    # without spinning up a real HTTP server (Faraday::Adapter::Test does not
    # support req.options.on_data the way we need for SSE).
    def drive_stream(fixture, chunk_size: 64)
      allow(client.instance_variable_get(:@conn)).to receive(:post) do |&block|
        req = OpenStruct.new(headers: {}, body: nil, options: OpenStruct.new)
        block.call(req)
        proc_cb = req.options.on_data
        # Slice the fixture into byte-sized pieces and feed each piece to the
        # callback. This mimics how Faraday's net_http adapter delivers chunks.
        fixture.bytes.each_slice(chunk_size) do |slice|
          chunk = slice.pack("c*").force_encoding("UTF-8")
          proc_cb.call(chunk, chunk.bytesize, nil)
        end
        nil
      end
    end

    it "accumulates token deltas and yields each fragment to the block" do
      drive_stream(OpenRouterStub.token_stream(fragments: %w[Hello there world]))
      yielded = []
      finish_reason, msg = client.stream_chat_completion(messages: messages, tools: tools) do |type, payload|
        yielded << [ type, payload ]
      end
      expect(finish_reason).to eq("stop")
      expect(msg["role"]).to eq("assistant")
      expect(msg["content"]).to eq("Hellothereworld")
      expect(yielded.map { |_, t| t }).to eq(%w[Hello there world])
    end

    it "concatenates a single tool_call's function.arguments fragments by index split across 5 chunks (RF-3)" do
      args_json = '{"binary":"ls","args":["-la","/tmp"],"cwd":"/tmp"}'
      drive_stream(OpenRouterStub.split_tool_call_stream(
        name: "run_command", arguments_json: args_json, chunks: 5, id: "call_x"
      ))
      finish_reason, msg = client.stream_chat_completion(messages: messages, tools: tools)
      expect(finish_reason).to eq("tool_calls")
      expect(msg["tool_calls"]).to be_an(Array).and(have_attributes(length: 1))
      tc = msg["tool_calls"].first
      expect(tc["id"]).to eq("call_x")
      expect(tc["function"]["name"]).to eq("run_command")
      expect(tc["function"]["arguments"]).to eq(args_json) # full reconstruction
    end

    it "preserves order of two parallel tool_calls by index (0 then 1)" do
      drive_stream(OpenRouterStub.two_tool_call_stream)
      _, msg = client.stream_chat_completion(messages: messages, tools: tools)
      expect(msg["tool_calls"].map { |tc| tc["function"]["name"] }).to eq(%w[run_command list_processes])
    end

    it "raises MidStreamError when finish_reason == 'error' (AGENT-10)" do
      drive_stream(OpenRouterStub.mid_stream_error_stream(message: "upstream model timed out"))
      expect { client.stream_chat_completion(messages: messages, tools: tools) }
        .to raise_error(described_class::MidStreamError, /upstream model timed out/)
    end

    it "treats `data: [DONE]` as end-of-stream without invoking JSON.parse on the literal" do
      # If [DONE] reached JSON.parse, we'd get a JSON::ParserError. The fixture
      # below has zero data lines but a [DONE] terminator. After parsing the
      # token block must not yield AND the defensive empty-stream guard must
      # raise NetworkError (a real `[DONE]`-only response from OpenRouter is
      # not a legitimate "completed" turn — it means the upstream model
      # produced no tokens, which should surface as an error to the operator
      # rather than a misleading `done(:completed)` broadcast).
      drive_stream(OpenRouterStub.done_line)
      yielded = []
      expect {
        client.stream_chat_completion(messages: messages, tools: tools) do |type, t|
          yielded << [ type, t ]
        end
      }.to raise_error(described_class::NetworkError, /empty stream/)
      expect(yielded).to be_empty
    end

    it "ignores `: OPENROUTER PROCESSING` heartbeat comment lines between data events" do
      fixture = OpenRouterStub.heartbeat_line + OpenRouterStub.token_stream(fragments: %w[ok])
      drive_stream(fixture)
      _, msg = client.stream_chat_completion(messages: messages, tools: tools)
      expect(msg["content"]).to eq("ok")
    end

    it "raises ArgumentError when called with a model not in ALLOWED_MODELS" do
      expect {
        client.stream_chat_completion(messages: messages, tools: tools, model: "evil/llm")
      }.to raise_error(ArgumentError, /ALLOWED_MODELS/)
    end

    it "stops yielding further tokens once abort_check is satisfied (cooperative mid-stream stop)" do
      # AGENT-07: an operator stop must interrupt the in-flight SSE read, not run
      # the whole response to completion. abort_check is polled per network chunk.
      drive_stream(OpenRouterStub.token_stream(fragments: %w[alpha beta gamma delta]), chunk_size: 16)
      yielded = []
      stop_requested = false
      finish_reason, msg = client.stream_chat_completion(
        messages: messages, tools: tools, abort_check: -> { stop_requested }
      ) do |type, payload|
        yielded << payload if type == :token
        stop_requested = true # request stop right after the first token batch
      end

      expect(yielded).not_to be_empty
      expect(yielded.length).to be < 4          # did NOT stream all four fragments
      expect(finish_reason).to be_nil           # aborted before the finish_reason line
      expect(msg["content"]).not_to include("delta")
    end
  end

  describe "Phase 19: SYSTEM_PROMPT_TEMPLATE interpolation (D-05)" do
    it "contains the platform and allowlist interpolation points" do
      expect(described_class::SYSTEM_PROMPT_TEMPLATE).to include("%{platform}")
      expect(described_class::SYSTEM_PROMPT_TEMPLATE).to include("%{allowlist}")
    end

    it "contains the locked allowed-commands line shape" do
      expect(described_class::SYSTEM_PROMPT_TEMPLATE).to match(
        /Allowed read-only commands on this %\{platform\} desktop: %\{allowlist\}\./
      )
    end

    it "still contains the AGENT-09 locale directive" do
      expect(described_class::SYSTEM_PROMPT_TEMPLATE).to include("same language as the user's last message")
    end

    it "format(...) produces an interpolated, non-frozen String" do
      out = format(described_class::SYSTEM_PROMPT_TEMPLATE, platform: "linux", allowlist: "ls, cat, grep")
      expect(out).to include("Allowed read-only commands on this linux desktop: ls, cat, grep.")
      expect(out).not_to be_frozen
    end
  end

  describe "Phase 19: stream_chat_completion captures `usage` block (3-tuple return)" do
    let(:messages) { [ { role: "user", content: "hi" } ] }
    let(:tools)    { [] }

    def drive_stream(fixture, chunk_size: 64)
      allow(client.instance_variable_get(:@conn)).to receive(:post) do |&block|
        req = OpenStruct.new(headers: {}, body: nil, options: OpenStruct.new)
        block.call(req)
        proc_cb = req.options.on_data
        fixture.bytes.each_slice(chunk_size) do |slice|
          chunk = slice.pack("c*").force_encoding("UTF-8")
          proc_cb.call(chunk, chunk.bytesize, nil)
        end
        nil
      end
    end

    it "returns [finish_reason, assistant_message, usage] when SSE final event includes usage" do
      fixture =
        OpenRouterStub.data_line(
          "choices" => [ { "index" => 0, "delta" => { "content" => "ok" } } ]
        ) +
        OpenRouterStub.data_line(
          "choices" => [ { "index" => 0, "delta" => {}, "finish_reason" => "stop" } ],
          "usage" => { "prompt_tokens" => 50, "completion_tokens" => 100, "total_tokens" => 150 }
        ) +
        OpenRouterStub.done_line
      drive_stream(fixture)

      finish_reason, _msg, usage = client.stream_chat_completion(messages: messages, tools: tools)
      expect(finish_reason).to eq("stop")
      expect(usage["prompt_tokens"]).to eq(50)
      expect(usage["completion_tokens"]).to eq(100)
      expect(usage["total_tokens"]).to eq(150)
    end

    it "returns nil for usage when SSE stream has no usage block" do
      drive_stream(OpenRouterStub.token_stream(fragments: [ "ok" ], finish_reason: "stop"))
      _finish_reason, _msg, usage = client.stream_chat_completion(messages: messages, tools: tools)
      expect(usage).to be_nil
    end
  end

  describe "#complete_json (AI-02, Phase 23)" do
    let(:messages) do
      [
        { role: "system", content: "you are a draft generator" },
        { role: "user",   content: "make a scenario that lists files in /tmp" }
      ]
    end
    let(:response_format) do
      { type: "json_schema", strict: true,
        json_schema: { name: "scenario_draft", schema: { type: "object" }, strict: true } }
    end
    let(:model) { OpenRouterClient::ALLOWED_MODELS.first }

    # Stub @conn.post(...) to (a) yield a captured `req` so the call-site can set
    # headers/timeout/body, (b) record what was set, (c) return a fake response
    # whose #body is a JSON-encoded chat-completion envelope OR raise the supplied
    # Faraday exception. Mirrors the existing #stream_chat_completion stub idiom
    # but for the non-SSE, response-based code path.
    def stub_post(response_body: nil, raise_with: nil)
      captured = { timeout: nil, body: nil, headers: {} }
      allow(client.instance_variable_get(:@conn)).to receive(:post) do |&block|
        req = OpenStruct.new(headers: {}, body: nil, options: OpenStruct.new)
        block.call(req)
        captured[:timeout] = req.options.timeout
        captured[:body]    = req.body
        captured[:headers] = req.headers
        raise raise_with if raise_with
        OpenStruct.new(body: response_body, status: 200)
      end
      captured
    end

    # Build a 200 OK chat-completion envelope whose choices[0].message.content
    # is a JSON-encoded string (the OpenAI-compatible structured-outputs shape).
    def envelope(content_hash, usage: { "prompt_tokens" => 100, "completion_tokens" => 200, "total_tokens" => 300 })
      {
        "choices" => [ { "index" => 0, "message" => { "role" => "assistant", "content" => content_hash.to_json } } ],
        "usage" => usage
      }.to_json
    end

    it "happy path: returns {content: Hash, usage: Hash} and sends stream:false in body" do
      draft = { "name" => "Test", "description" => "d", "command_steps" => [] }
      captured = stub_post(response_body: envelope(draft))

      result = client.complete_json(messages: messages, response_format: response_format, model: model)

      expect(result).to eq(
        content: draft,
        usage:   { "prompt_tokens" => 100, "completion_tokens" => 200, "total_tokens" => 300 }
      )
      # Pitfall #1: strict-mode contract requires stream:false explicitly.
      expect(captured[:body]).to be_a(String)
      sent = JSON.parse(captured[:body])
      expect(sent["stream"]).to eq(false)
      expect(sent["model"]).to eq(model)
      expect(sent["temperature"]).to eq(0.2)
      expect(sent["max_tokens"]).to eq(3000)
      expect(sent["response_format"]).to be_a(Hash)
    end

    it "overrides per-request timeout to COMPLETE_JSON_TIMEOUT_S = 60 (NOT connection default 120)" do
      captured = stub_post(response_body: envelope({ "name" => "x", "description" => "", "command_steps" => [] }))

      client.complete_json(messages: messages, response_format: response_format, model: model)

      expect(captured[:timeout]).to eq(60)
      expect(captured[:timeout]).to eq(OpenRouterClient::COMPLETE_JSON_TIMEOUT_S)
      # The synchronous one-shot must be sized differently from the streaming path.
      expect(captured[:timeout]).not_to eq(OpenRouterClient::READ_TIMEOUT_S)
    end

    it "double-parses: choices[0].message.content is a JSON-encoded string, returned as Hash" do
      draft = { "name" => "T", "description" => "d", "command_steps" => [ { "binary" => "ls" } ] }
      stub_post(response_body: envelope(draft))

      result = client.complete_json(messages: messages, response_format: response_format, model: model)

      # If the inner JSON.parse(content) hadn't run, result[:content] would be a String.
      expect(result[:content]).to be_a(Hash)
      expect(result[:content]["command_steps"]).to be_an(Array)
      expect(result[:content]["command_steps"].first).to be_a(Hash)
    end

    it "HTTP 429 → RateLimitError" do
      stub_post(raise_with: Faraday::ClientError.new(nil, { status: 429, body: "" }))

      expect { client.complete_json(messages: messages, response_format: response_format, model: model) }
        .to raise_error(OpenRouterClient::RateLimitError, /rate_limited/)
    end

    it "HTTP 500 → NetworkError" do
      stub_post(raise_with: Faraday::ServerError.new(nil, { status: 500, body: "" }))

      expect { client.complete_json(messages: messages, response_format: response_format, model: model) }
        .to raise_error(OpenRouterClient::NetworkError, /openrouter http 500/)
    end

    it "non-JSON content → NetworkError (markdown-fenced / HTML / upstream garbage)" do
      stub_post(response_body: "<html>upstream error</html>")

      expect { client.complete_json(messages: messages, response_format: response_format, model: model) }
        .to raise_error(OpenRouterClient::NetworkError, /non-json/)
    end

    it "raises ArgumentError when model is not in ALLOWED_MODELS" do
      # No HTTP stub needed — the guard fires before @conn.post is reached.
      expect {
        client.complete_json(
          messages: [], response_format: response_format, model: "not-allowed/fake-model"
        )
      }.to raise_error(ArgumentError, /not in ALLOWED_MODELS/)
    end

    it "empty content from upstream → NetworkError" do
      empty_env = { "choices" => [ { "index" => 0, "message" => { "role" => "assistant", "content" => "" } } ] }.to_json
      stub_post(response_body: empty_env)

      expect { client.complete_json(messages: messages, response_format: response_format, model: model) }
        .to raise_error(OpenRouterClient::NetworkError, /empty content/)
    end

    it "Faraday::TimeoutError → NetworkError" do
      stub_post(raise_with: Faraday::TimeoutError.new("execution expired"))

      expect { client.complete_json(messages: messages, response_format: response_format, model: model) }
        .to raise_error(OpenRouterClient::NetworkError, /unreachable/)
    end
  end
end
