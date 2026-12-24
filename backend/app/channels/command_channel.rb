# frozen_string_literal: true

class CommandChannel < ApplicationCable::Channel
  # Command prefix to permissions_group attribute mapping
  PERMISSION_PREFIX_MAP = {
    "keyboard." => :access_keyboard,
    "mouse." => :access_mouse,
    "terminal." => :access_terminal,
    "screen." => :see_screen,
    "webrtc." => :see_screen,
    "audio." => :see_screen,
    "power." => :manage_power
  }.freeze

  # All-true snapshot for owners; otherwise the recipient's permissions_group
  # projected to the 8 permission keys the desktop consumes. Returns a hash
  # with symbol keys so ActionCable serializes uniformly.
  PERMISSION_KEYS = %i[see_screen access_mouse access_keyboard access_terminal manage_power access_clipboard files_read files_write].freeze

  # How many of a guest's own commands may wait for an answer. Older ones are
  # forgotten, because not every command is answered.
  MAX_AWAITED_ANSWERS = 200

  def subscribed
    connection.client_type == "desktop" ? subscribe_desktop : subscribe_web
  end

  def receive(data)
    connection.client_type == "web" ? handle_web_message(data) : handle_desktop_message(data)
  end

  private

  # Subscription Handlers

  def subscribe_desktop
    unless valid_desktop_subscription?
      Rails.logger.warn "[Channel] Rejecting desktop subscription: device does not belong to user"
      reject
      return
    end

    stream_from device_stream(connection.current_device)
  end

  def subscribe_web
    unless valid_web_subscription?
      Rails.logger.warn "[Channel] Rejecting web subscription: access denied for " \
                        "user_id=#{connection.current_user&.id} device_id=#{connection.target_device&.id}"
      reject
      return
    end

    # Commands arrive and answers leave on different threads.
    @awaited_answers = {}
    @awaited_answers_lock = Mutex.new
    # All viewers of a device share this stream, so each message is checked here.
    stream_from(user_to_device_stream(connection.target_device), coder: ActiveSupport::JSON) do |message|
      visible = visible_to_viewer(message)
      transmit(visible) if visible
    end
    # Web "in-use" presence is TTL-tracked in Rails.cache. Mark on subscribe so
    # the very first /devices read sees "used", then refresh on each heartbeat.
    Device.mark_web_present(connection.target_device.id)
  end

  def valid_desktop_subscription?
    connection.current_device &&
      connection.current_device.user_id == connection.current_user.id
  end

  def valid_web_subscription?
    device = connection.target_device
    user = connection.current_user

    return false unless device && user

    device_owner?(device, user) || device_shared_with?(device, user)
  end

  # Message Handlers

  def handle_web_message(data)
    command = data["command"]
    payload = data["payload"]
    message_id = data["id"]

    if command == "heartbeat"
      Device.mark_web_present(connection.target_device.id) if valid_web_subscription?
      return
    end

    unless owner_or_allowed_command?(command)
      Rails.logger.info "[Channel] Blocking command '#{command}' for " \
                        "user_id=#{connection.current_user.id} device_id=#{connection.target_device.id}"
      return
    end

    envelope = {
      from: connection.current_user.username,
      id: viewer_is_owner? ? message_id : await_answer(message_id, command),
      command: command,
      payload: payload
    }

    # The desktop reads `permissions` off the `webrtc.offer` envelope and
    # stores it on the active peer connection. Sending it only on offer
    # (not every keystroke) keeps the broadcast payload small.
    if command == "webrtc.offer"
      envelope[:permissions] = permission_snapshot_for(connection.current_user, connection.target_device)
      # The access can have ended since the check above.
      return unless envelope[:permissions][:see_screen]
    end

    broadcast_to_device(connection.target_device, envelope)
  end

  # What this viewer gets of a message from the device, or nil. Owners see everything.
  # Guests see what their permissions cover now: looked up for every message, so
  # that a withdrawal counts at once. An answer names only the id of its command,
  # so a guest gets answers to their own commands and no others.
  def visible_to_viewer(message)
    return message if viewer_is_owner?

    if message["command"]
      message if command_allowed_for_shared_user?(message["command"])
    else
      command, id = take_awaited(message["id"])
      message.merge("id" => id) if command_allowed_for_shared_user?(command)
    end
  end

  # Remembers a guest's command and returns the id to send it with. Never the
  # guest's own id: with a known one, such as that of a scenario step, a guest
  # could receive or replace the answer to somebody else's command.
  def await_answer(id, command)
    return if id.blank?

    issued = SecureRandom.uuid
    @awaited_answers_lock.synchronize do
      @awaited_answers[issued] = [ command, id ]
      @awaited_answers.shift if @awaited_answers.size > MAX_AWAITED_ANSWERS
    end
    issued
  end

  def take_awaited(issued_id)
    @awaited_answers_lock.synchronize { @awaited_answers.delete(issued_id) }
  end

  def handle_desktop_message(data)
    command = data["command"]

    if command == "heartbeat"
      connection.current_device&.update_columns(last_active_at: Time.current)
      return
    end

    if command == "permissions.request"
      answer_permissions_request(data["payload"])
      return
    end

    # AI-tool responses share the desktop response shape with operator
    # commands -- both deliver `{id, status, result|error}`. Disambiguate
    # by checking whether the id matches an outstanding AgentRunner dispatch.
    # If yes, deliver to CommandBridge (AgentRunner thread reads the queue);
    # otherwise fall through to the normal user broadcast.
    if CommandBridge.has_pending?(data["id"])
      CommandBridge.deliver(data["id"], build_response_payload(data))
      return
    end

    if screen_command?(command) || webrtc_command?(command) || terminal_streaming_command?(command)
      broadcast_screen_data(data)
    else
      broadcast_command_response(data)
    end
  end

  # The device asks after every reconnect, because it missed what was announced
  # meanwhile. Only guests have permissions that can change; without a share the
  # answer allows nothing, so it must never go out for the owner.
  def answer_permissions_request(payload)
    viewer_id = payload["viewer_id"] if payload.is_a?(Hash)
    device = connection.current_device
    return unless viewer_id.is_a?(String) && viewer_id.present? && viewer_id != device.user_id

    PermissionsBroadcaster.answer(user_id: viewer_id, device_id: device.id)
  end

  def broadcast_screen_data(data)
    # Remove ActionCable-added metadata before forwarding
    outgoing = data.except("action")

    broadcast_to_user(
      connection.current_user,
      connection.current_device,
      outgoing
    )
  end

  def broadcast_command_response(data)
    response = build_response_payload(data)

    broadcast_to_user(
      connection.current_user,
      connection.current_device,
      response
    )
  end

  def build_response_payload(data)
    {
      id: data["id"],
      status: data["status"]
    }.tap do |payload|
      # AI tool parse_response methods access nested fields via `dig(:result,
      # :stdout)` etc. with symbol keys. The desktop response arrives as a
      # JSON-parsed hash with string keys, so symbolize recursively at the
      # boundary -- otherwise every dig returns nil and tools see empty
      # results. Arrays of hashes (e.g. terminal.listProcesses) are recursed
      # into so per-row keys symbolize too.
      payload[:result] = deep_symbolize(data["result"]) if data["result"]
      payload[:error] = data["error"] if data["error"]
    end
  end

  def deep_symbolize(obj)
    case obj
    when Hash  then obj.each_with_object({}) { |(k, v), h| h[k.to_sym] = deep_symbolize(v) }
    when Array then obj.map { |item| deep_symbolize(item) }
    else obj
    end
  end

  # Permission Helpers

  def owner_or_allowed_command?(command)
    viewer_is_owner? || command_allowed_for_shared_user?(command)
  end

  def command_allowed_for_shared_user?(command)
    return false if command.nil?

    permission_attr = permission_for_command(command)
    return false unless permission_attr

    share = find_device_share
    return false unless share&.permissions_group

    share.permissions_group.public_send(permission_attr)
  end

  def permission_for_command(command)
    PERMISSION_PREFIX_MAP.find { |prefix, _| command.start_with?(prefix) }&.last
  end

  def find_device_share
    DeviceShare.granting(user_id: connection.current_user.id, device_id: connection.target_device.id)
  end

  # Also says who connects and for how long: the device ends the session by
  # itself, because the picture, files and clipboard do not pass through here.
  def permission_snapshot_for(user, device)
    snapshot =
      if device_owner?(device, user)
        PERMISSION_KEYS.index_with { true }.merge(expires_in: nil)
      else
        PermissionsBroadcaster.snapshot(find_device_share)
      end
    snapshot.merge(viewer_id: user.id)
  end

  # Device Access Helpers

  def viewer_is_owner?
    device_owner?(connection.target_device, connection.current_user)
  end

  def device_owner?(device, user)
    device.user_id == user.id
  end

  def device_shared_with?(device, user)
    DeviceShare.current.exists?(user_id: user.id, device_id: device.id)
  end

  def screen_command?(command)
    command&.start_with?("screen.")
  end

  def webrtc_command?(command)
    command&.start_with?("webrtc.")
  end

  def terminal_streaming_command?(command)
    command&.start_with?("terminal.output")
  end

  # Stream Name Generators

  def device_stream(device)
    "device_#{device.id}"
  end

  def user_to_device_stream(device)
    "user_#{device.user_id}_to_#{device.id}"
  end

  # Broadcast Helpers

  def broadcast_to_device(device, payload)
    ActionCable.server.broadcast(device_stream(device), payload)
  end

  def broadcast_to_user(user, device, payload)
    ActionCable.server.broadcast("user_#{user.id}_to_#{device.id}", payload)
  end
end
