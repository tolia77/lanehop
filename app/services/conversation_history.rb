# frozen_string_literal: true

# ConversationHistory
# -------------------
# Pure transforms for the cross-prompt assistant history that AssistantChannel
# harvests from a finished AgentRunner and seeds into the next one.
#
# Message arrays mix key styles: runner-appended messages are symbol-keyed,
# OpenRouter responses are string-keyed. Both helpers handle both.
module ConversationHistory
  module_function

  # A run that died mid-tool-call (user stop, thread kill, error) can leave a
  # trailing assistant message whose tool_calls never received a role:"tool"
  # reply -- an invalid OpenAI-format history that OpenRouter rejects. Append
  # a synthetic interrupted reply for each orphaned tool_call_id.
  def sanitize(messages)
    answered = messages
      .select { |m| field(m, :role) == "tool" }
      .map    { |m| field(m, :tool_call_id) }

    out = []
    messages.each do |m|
      out << m
      next unless field(m, :role) == "assistant"

      Array(field(m, :tool_calls)).each do |tc|
        id = tc["id"] || tc[:id]
        next if id.nil? || answered.include?(id)
        out << { role: "tool", tool_call_id: id, content: { error: "interrupted" }.to_json }
        answered << id
      end
    end
    out
  end

  # Drop oldest whole exchanges (a role:"user" message plus everything up to
  # the next role:"user" message) until the serialized history fits the cap.
  # Whole-exchange dropping guarantees tool_call/tool pairs are never split.
  def trim(messages, cap:)
    msgs = messages
    while msgs.to_json.bytesize > cap
      first_user = msgs.index { |m| field(m, :role) == "user" }
      return [] if first_user.nil? # no user message at all -- nothing salvageable

      rest = msgs[(first_user + 1)..]
      next_user = rest.index { |m| field(m, :role) == "user" }
      return [] if next_user.nil?  # single oversized exchange -- start fresh

      msgs = rest[next_user..]
    end
    msgs
  end

  def field(message, key)
    message.key?(key) ? message[key] : message[key.to_s]
  end
end
