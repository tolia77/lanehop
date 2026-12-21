# frozen_string_literal: true

require "concurrent"
require "concurrent/atomic/atomic_boolean"
require "json"
require "securerandom"

# AgentRunner
# In-process Thread driver for the multi-turn agent loop. Spawned by
# AssistantChannel#run_prompt; lives until completion, error, any of the four
# loop-control caps, or AssistantChannel#unsubscribed (Thread#kill + 1.0s join).
#
# Owns:
#   - The four loop-control caps (MAX_TURNS, WALL_CLOCK_SECONDS,
#     loop-detector triple, user-stop AtomicBoolean)
#   - The token flush timer (Concurrent::TimerTask @ FLUSH_INTERVAL_SECONDS)
#   - The Mutex-guarded seq counter
#   - The session_token (per-prompt UUID)
#   - The rolling tool-output history (HISTORY_BYTE_CAP byte cap)
#   - The ensure-block fail-safe terminator
#
# Broadcasts these envelope types:
#   token | tool_call_start | tool_call_result | done | error |
#   requires_confirmation | quota_warning
#
# Logging contract: never log prompt content, tool output, message body, or
# the API key. Lines carry only the [AgentRunner] tag + exception class.
class AgentRunner
  # Loop-control caps (single source of truth)
  MAX_TURNS              = 25
  WALL_CLOCK_SECONDS     = 120    # must match OpenRouterClient::READ_TIMEOUT_S
  FLUSH_INTERVAL_SECONDS = 0.075  # mid-range of the 50-100 ms flush window
  HISTORY_BYTE_CAP       = 4_096  # last 4 KB of rolling stdout/stderr
  CONVERSATION_BYTE_CAP  = 24_576 # cross-prompt history cap; trimmed channel-side at harvest

  # Stop reason codes (for `done` broadcast envelope)
  STOP_REASONS = %w[completed max_turns wall_clock loop_detected user_stopped quota tab_closed].freeze

  attr_reader :session_token, :ai_session, :messages

  def initialize(user:, device:, prompt:, model:, session_token:, history: [], openrouter_client: nil)
    @user           = user
    @device         = device
    @prompt         = prompt.to_s
    @model          = model
    @session_token  = session_token

    @client         = openrouter_client || OpenRouterClient.new(model: model)

    @seq            = 0
    @seq_mutex      = Mutex.new

    @flush_buffer   = []
    @flush_mutex    = Mutex.new
    @flush_timer    = build_flush_timer

    @stop_flag      = Concurrent::AtomicBoolean.new(false)
    @flush_stopped  = Concurrent::AtomicBoolean.new(false)
    @last_tool_call_triple = nil  # loop detector; populated only after run_command dispatches

    # Rolling history of recent tool_call_result text content for grounding.
    @history_text   = +""

    @terminated     = false  # flipped by broadcast_done / broadcast_error

    # The agent is deliberately NOT told which commands auto-approve: it may
    # propose any command, and CommandPolicy gates anything non-read-only behind
    # operator confirmation at dispatch time. Only the platform is injected so
    # the model uses OS-native command syntax.
    platform_label = @device.platform_name.to_s.presence || "unknown"
    system_content = format(OpenRouterClient::SYSTEM_PROMPT_TEMPLATE,
      platform: platform_label)

    @messages = [ { role: "system", content: system_content } ] +
                Array(history) +
                [ { role: "user", content: @prompt } ]

    @session_input_tokens  = 0
    @session_output_tokens = 0
    @stop_reason           = nil
    @ai_session            = nil
    @quota_warning_emitted = Concurrent::AtomicBoolean.new(false)
    @quota_warning_mutex   = Mutex.new

    @pending_confirmation_queue = nil
    @pending_queue_mutex        = Mutex.new

    @started_monotonic = nil
  end

  # Cooperative stop. Loop checks at turn boundaries.
  def request_stop
    @stop_flag.make_true
    @pending_queue_mutex.synchronize do
      @pending_confirmation_queue&.push({ decision: "user_stopped" })
    end
  end

  # AssistantChannel#unsubscribed already calls Thread#kill + join(1.0); we
  # expose this for symmetry / spec readability.
  def stop_flag_set?
    @stop_flag.true?
  end

  def with_pending_confirmation_queue(queue)
    @pending_queue_mutex.synchronize { @pending_confirmation_queue = queue }
    yield
  ensure
    @pending_queue_mutex.synchronize { @pending_confirmation_queue = nil }
  end

  def wall_clock_remaining
    return WALL_CLOCK_SECONDS unless @started_monotonic
    elapsed = Process.clock_gettime(Process::CLOCK_MONOTONIC) - @started_monotonic
    [ WALL_CLOCK_SECONDS - elapsed, 0 ].max
  end

  def emit_requires_confirmation(envelope)
    emit(envelope)
  end

  # The main loop. Spawned in a Thread by AssistantChannel#run_prompt.
  def run
    # Lease a connection from the pool for the lifetime of this thread.
    # All DB calls in the run body AND in the ensure block share this single
    # leased connection. ONE wrap at thread entry — do not nest at individual
    # call sites (double-checkout leak).
    ActiveRecord::Base.connection_pool.with_connection do
      @started_monotonic = Process.clock_gettime(Process::CLOCK_MONOTONIC)
      started_monotonic = @started_monotonic
      turn_count = 0

      @flush_timer.execute
      @ai_session = AiSession.create!(
        user: @user,
        device: @device,
        started_at: Time.current,
        model: @model
      )

      loop do
        # Turn-boundary checks: user stop, wall-clock cap, turn cap.
        return broadcast_done(:user_stopped) if @stop_flag.true?
        if (Process.clock_gettime(Process::CLOCK_MONOTONIC) - started_monotonic) > WALL_CLOCK_SECONDS
          return broadcast_done(:wall_clock)
        end
        if turn_count >= MAX_TURNS
          attempt_wrap_up_turn
          return broadcast_done(:max_turns)
        end

        AiUsage.refuse_if_exceeded!(@user)

        # Call OpenRouter with the running message history. abort_check lets a
        # stop requested mid-stream interrupt the in-flight SSE read instead of
        # streaming the whole response.
        finish_reason, assistant_msg, usage = @client.stream_chat_completion(
          messages:    @messages,
          tools:       AiTools.all_definitions,
          model:       @model,
          abort_check: -> { @stop_flag.true? }
        ) do |type, payload|
          push_token_to_buffer(payload) if type == :token
        end

        @messages << assistant_msg

        if usage
          input_tokens  = usage["prompt_tokens"].to_i + usage["reasoning_tokens"].to_i
          output_tokens = usage["completion_tokens"].to_i
          new_total = AiUsage.charge!(@user, input_tokens: input_tokens, output_tokens: output_tokens)
          @session_input_tokens += input_tokens
          @session_output_tokens += output_tokens
          maybe_emit_quota_warning(new_total)
        end

        # Honor a stop requested DURING the stream. The top-of-loop check only
        # fires at the next turn boundary, which never arrives for a single-turn
        # response -- so without this, pressing stop on a plain answer did nothing
        # and the run mislabeled itself :completed.
        return broadcast_done(:user_stopped) if @stop_flag.true?

        if finish_reason == "tool_calls"
          handled = handle_tool_calls(assistant_msg["tool_calls"])
          return if handled == :loop_detected  # broadcast already sent
          turn_count += 1
          # Continue loop -- next iteration calls OpenRouter again with appended tool results.
        else
          # finish_reason in {"stop", "length", "content_filter"} -- non-tool final.
          return broadcast_done(:completed)
        end
      end
    rescue AiUsage::QuotaExceededError => e
      Rails.logger.warn "[AgentRunner] quota exceeded: user=#{@user.id} used=#{e.tokens_used}/#{e.limit}"
      # broadcast_done(:quota) is the WS equivalent of the HTTP 402
      # plan_limit_reached envelope. limit_name carries the same semantic key
      # as the HTTP shape without forcing the HTTP renderer onto the WS transport.
      broadcast_done(:quota, tokens_used: e.tokens_used, limit: e.limit, limit_name: "ai_token_limit")
    rescue OpenRouterClient::OpenRouterError => e
      Rails.logger.warn "[AgentRunner] openrouter error: #{e.class}"
      broadcast_error(source: "openrouter", message: e.message)
    rescue ArgumentError => e
      # Unknown tool name / illegal argument from AiTools.fetch.
      Rails.logger.warn "[AgentRunner] argument error: #{e.class}"
      broadcast_error(source: "internal", message: e.message)
    rescue StandardError => e
      Rails.logger.error "[AgentRunner] unexpected: #{e.class}"
      broadcast_error(source: "internal", message: "internal_error")
    ensure
      # Final flush: drain any tokens left in the buffer. Flush once more
      # while the gate is still open, then close it before shutting down the
      # timer so a late TimerTask fire sees the gate and returns early instead
      # of broadcasting to a dead stream.
      flush_tokens
      @flush_stopped.make_true
      @flush_timer&.shutdown
      if @ai_session && @ai_session.ended_at.nil?
        @ai_session.update!(
          ended_at: Time.current,
          turn_count: turn_count.to_i,
          input_tokens: @session_input_tokens,
          output_tokens: @session_output_tokens,
          stop_reason: @stop_reason.presence || "error"
        )
      end
      # Fail-safe terminator: if the loop somehow exited without calling
      # broadcast_done / broadcast_error (e.g. Thread#kill before any rescue ran),
      # emit one ourselves so the frontend never sees a frozen spinner.
      unless @terminated
        emit(type: "error", source: "internal", message: "agent thread exited unexpectedly")
        @terminated = true
      end
    end
  rescue ActiveRecord::ConnectionTimeoutError => e
    # Pool-checkout hardening: if the pool checkout itself fails (exhausted
    # pool — the very failure mode the with_connection wrap defends against),
    # the with_connection block body never ran, so none of its rescue/ensure
    # fail-safes fired. Perform the DB-free fail-safes here so the frontend
    # never sees a frozen spinner.
    Rails.logger.error "[AgentRunner] pool checkout failed: #{e.class}"
    @flush_stopped.make_true
    @flush_timer&.shutdown
    unless @terminated
      emit(type: "error", source: "internal", message: "internal_error")
      @terminated = true
    end
  end

  private

  # Flush timer
  def build_flush_timer
    Concurrent::TimerTask.new(execution_interval: FLUSH_INTERVAL_SECONDS) do
      flush_tokens
    rescue StandardError => e
      Rails.logger.warn "[AgentRunner] flush error: #{e.class}"
    end
  end

  def push_token_to_buffer(token_str)
    @flush_mutex.synchronize { @flush_buffer << token_str }
  end

  # Batch tokens on a ~50-100ms cadence. Rationale: DB row pressure (Solid
  # Cable writes one row per broadcast) plus frontend rendering smoothness.
  def flush_tokens
    return if @flush_stopped.true?
    @flush_mutex.synchronize { drain_and_emit_tokens_locked }
  end

  # Must be called while holding @flush_mutex. Drains the buffer AND emits the
  # token envelope inside the lock: if the timer thread drained outside the
  # lock and was preempted before emit, broadcast_done could emit the terminal
  # envelope first and the drained tokens would trail it with a higher seq.
  # broadcast_done / broadcast_error take the same mutex around their
  # flush + terminal-emit pair, making the two sequences mutually atomic.
  def drain_and_emit_tokens_locked
    return if @flush_buffer.empty?
    joined = @flush_buffer.join
    @flush_buffer.clear
    emit(type: "token", content: joined)
  end

  # Tool-call handling
  def handle_tool_calls(tool_calls)
    # Sequential dispatch within a single assistant turn.
    Array(tool_calls).each do |tc|
      name         = tc.dig("function", "name")
      tool_call_id = tc["id"] || SecureRandom.uuid  # defensive; OpenRouter always sends id
      args_json    = tc.dig("function", "arguments")
      args         = parse_arguments(args_json)

      # Loop-detector (only meaningful for run_command):
      if name == "run_command" && args.is_a?(Hash)
        triple = [ args[:binary] || args["binary"], args[:args] || args["args"], args[:cwd] || args["cwd"] ]
        if triple == @last_tool_call_triple
          broadcast_done(:loop_detected, message: "Agent appears stuck -- try rephrasing")
          return :loop_detected
        end
        @last_tool_call_triple = triple
      end

      tool_klass = begin
        AiTools.fetch(name)
      rescue ArgumentError
        nil
      end

      if tool_klass.nil?
        result = { error: "unknown_tool", name: name }
        emit(type: "tool_call_start", name: name, label: name, args: args, tool_call_id: tool_call_id)
        emit(type: "tool_call_result", name: name, tool_call_id: tool_call_id, result: result)
        append_tool_message(tool_call_id, result)
        next
      end

      # Broadcast the start with HUMAN_LABEL + structured args.
      emit(type: "tool_call_start",
           name: name, label: tool_klass::HUMAN_LABEL,
           args: args, tool_call_id: tool_call_id)

      result = tool_klass.new(device: @device, agent_runner: self, tool_call_id: tool_call_id)
        .call(args.is_a?(Hash) ? args.transform_keys(&:to_sym) : {})

      # Broadcast the result envelope; raw OpenRouter JSON never broadcast.
      emit(type: "tool_call_result",
           name: name, tool_call_id: tool_call_id, result: result)

      # Append textual content from this tool result to the rolling history.
      append_to_history(result)

      # Feed result back into the message stream as role: "tool".
      append_tool_message(tool_call_id, result)
    end
    :ok
  end

  def append_tool_message(tool_call_id, result)
    @messages << {
      role: "tool",
      tool_call_id: tool_call_id,
      # content is a STRING (JSON-serialized) -- the LLM expects a string body.
      content: result.to_json
    }
  end

  def parse_arguments(args_json)
    return {} if args_json.nil? || args_json.empty?
    JSON.parse(args_json, symbolize_names: false)
  rescue JSON::ParserError
    {}  # AgentRunner passes the empty hash to AiTools::Base#call which returns invalid_arguments.
  end

  # Rolling history: keep only the last HISTORY_BYTE_CAP bytes of concatenated
  # stdout/stderr text so the LLM sees a bounded grounding window.
  def append_to_history(result)
    return unless result.is_a?(Hash)
    text_parts = []
    stdout = result[:stdout] || result["stdout"]
    stderr = result[:stderr] || result["stderr"]
    text_parts << stdout if stdout.is_a?(String)
    text_parts << stderr if stderr.is_a?(String)
    return if text_parts.empty?
    @history_text << "\n#{text_parts.join("\n")}"
    if @history_text.bytesize > HISTORY_BYTE_CAP
      # Trim from the LEFT; keep most recent text.
      excess = @history_text.bytesize - HISTORY_BYTE_CAP
      @history_text = +(@history_text.byteslice(excess, @history_text.bytesize - excess) || "")
    end
  end

  # Wrap-up turn (best-effort; failure does not block max_turns broadcast)
  def attempt_wrap_up_turn
    wrap_up_msgs = @messages + [ { role: "user", content: "You have reached the 25-turn cap. Briefly synthesize what you found in 1-2 sentences." } ]
    @client.stream_chat_completion(messages: wrap_up_msgs, tools: [], model: @model) do |type, payload|
      push_token_to_buffer(payload) if type == :token
    end
    flush_tokens
  rescue StandardError => e
    Rails.logger.warn "[AgentRunner] wrap-up turn failed: #{e.class}"
  end

  # Broadcast helpers
  def stream_name
    "assistant_#{@user.id}_to_#{@device.id}"
  end

  def next_seq
    @seq_mutex.synchronize { @seq += 1 }
  end

  def emit(payload)
    # seq + session_token attach BEFORE broadcast (anti-race).
    envelope = {
      seq: next_seq,
      session_token: @session_token
    }.merge(payload)
    ActionCable.server.broadcast(stream_name, envelope)
  end

  def maybe_emit_quota_warning(new_total)
    limit = PlanEntitlements.for(@user).ai_daily_token_limit
    return unless new_total >= (0.8 * limit)

    should_emit = if @quota_warning_emitted.respond_to?(:compare_and_set)
      @quota_warning_emitted.compare_and_set(false, true)
    else
      @quota_warning_mutex.synchronize do
        if @quota_warning_emitted.true?
          false
        else
          @quota_warning_emitted.make_true
          true
        end
      end
    end
    return unless should_emit

    emit(type: "quota_warning", percent: 80, tokens_used: new_total, limit: limit)
  end

  def broadcast_done(reason, **extra)
    @stop_reason = reason.to_s
    # Hold @flush_mutex across {final flush, done emit} so no timer-thread
    # token emit can interleave between them (see drain_and_emit_tokens_locked).
    @flush_mutex.synchronize do
      drain_and_emit_tokens_locked  # ensure no tokens trail the done envelope
      emit({ type: "done", stop_reason: reason.to_s }.merge(extra))
    end
    @terminated = true
  end

  def broadcast_error(source:, message:)
    @stop_reason ||= "error"
    @flush_mutex.synchronize do
      drain_and_emit_tokens_locked
      emit(type: "error", source: source, message: message)
    end
    @terminated = true
  end
end
