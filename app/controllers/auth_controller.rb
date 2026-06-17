class AuthController < ApplicationController
  ACCESS_EXP_MIN = ENV["JWT_ACCESS_EXPIRATION_MINUTES"].to_i
  REFRESH_EXP_DAYS = ENV["JWT_REFRESH_EXPIRATION_DAYS"].to_i

  def login
    email = params[:email]
    password = params[:password]
    client_type = params[:client_type] || "web"
    device_id = params[:device_id]
    device_name = params[:device_name] || "New device"
    @user = User.find_by(email: email)
    if @user&.authenticate(password)
      if client_type == "desktop"
        @device = Device.find_by(id: device_id) if device_id.present?

        if @device && @device.user == @user
          @device.update(platform_name: params[:platform_name], platform_version: params[:platform_version])
        else
          # No stored device_id, or it belongs to a different account (account
          # switch on this machine) -> mint a fresh device for this user.
          @device = Device.new(user: @user, name: device_name, platform_name: params[:platform_name], platform_version: params[:platform_version])
          unless @device.save
            render_error("validation_failed", "Validation failed", details: @device.errors, status: :unprocessable_entity)
            return
          end
        end
      end

      # Changed: attach device to session only for desktop clients
      session = if client_type == "desktop"
                  Session.new(user: @user, client_type: client_type, device: @device)
                else
                  Session.new(user: @user, client_type: client_type)
                end

      if session.save
        access_payload = {
          sub: @user.id,
          jti: session.jti,
          session_key: session.session_key,
          exp: ACCESS_EXP_MIN.minutes.from_now.to_i
        }
        refresh_payload = {
          sub: @user.id,
          jti: session.jti,
          session_key: session.session_key,
          exp: session.expires_at.to_i
        }
        if client_type == "desktop"
          access_payload[:device_id] = session.device_id
          refresh_payload[:device_id] = session.device_id
        end

        access_token = JWTUtils.encode_access(access_payload)
        refresh_token = JWTUtils.encode_refresh(refresh_payload)

        set_auth_cookies(access_token, refresh_token)
        # return tokens in response body prefixed with "Bearer "
        res = { user_id: @user.id, role: @user.role, access_token: format_token(access_token), refresh_token: format_token(refresh_token) }
        res["device_id"] = @device.id if @device
        render_success(res)
      else
        render_error("internal_error", "Failed to create session", status: :internal_server_error)
      end
    else
      render_error("unauthorized", "Invalid email or password", status: :unauthorized)
    end
  end

  def register
    @user = User.new(user_params)
    if @user.save
      client_type = params[:client_type] || "web"
      session = Session.new(user: @user, client_type: client_type)
      if session.save
        access_token = JWTUtils.encode_access(
          { sub: @user.id, jti: session.jti, session_key: session.session_key, exp: ACCESS_EXP_MIN.minutes.from_now.to_i }
        )
        refresh_token = JWTUtils.encode_refresh(
          { sub: @user.id, jti: session.jti, session_key: session.session_key, exp: session.expires_at.to_i }
        )
        set_auth_cookies(access_token, refresh_token)
        render_success({ user_id: @user.id, access_token: format_token(access_token), refresh_token: format_token(refresh_token), user: @user.as_json(except: [:password_digest]) }, status: :created)
      else
        @user.destroy
        render_error("internal_error", "Failed to create session", status: :internal_server_error)
      end
    else
      render_error("validation_failed", "Validation failed", details: @user.errors, status: :unprocessable_entity)
    end
  end

  def logout
    access_token = request.headers["Authorization"]&.split(" ")&.last || cookies.encrypted[:access_token]
    refresh_token = request.headers["Refresh-Token"]&.split(" ")&.last || cookies.encrypted[:refresh_token]

    unless access_token.present? || refresh_token.present?
      render_error("unauthorized", "Invalid token", status: :unauthorized)
      return
    end

    payload = nil
    begin
      payload = JWTUtils.decode_access(access_token)[0] if access_token.present?
    rescue JWT::DecodeError, JWT::ExpiredSignature
      payload = nil
    end

    if payload.nil? && refresh_token.present?
      begin
        payload = JWTUtils.decode_refresh(refresh_token)[0]
      rescue JWT::DecodeError, JWT::ExpiredSignature
        payload = nil
      end
    end

    if payload.nil?
      render_error("unauthorized", "Invalid token", status: :unauthorized)
      return
    end

    user_id = payload["sub"]
    jti = payload["jti"]
    session_key = payload["session_key"]

    session = Session.find_by(user_id: user_id, jti: jti, session_key: session_key)
    session&.update(status: "revoked")

    cookies.delete(:access_token)
    cookies.delete(:refresh_token)

    render_success({ message: "Logged out" })
  end

  def refresh
    refresh_token = params[:refresh_token].to_s.split.last.presence ||
                    request.headers["Refresh-Token"]&.split(" ")&.last ||
                    cookies.encrypted[:refresh_token]

    unless refresh_token.present?
      render_error("unauthorized", "Invalid refresh token", status: :unauthorized)
      return
    end

    begin
      decoded = JWTUtils.decode_refresh(refresh_token)
      payload = decoded[0]
      user_id = payload["sub"]
      jti = payload["jti"]
      session_key = payload["session_key"]
      device_id_from_token = payload["device_id"]

      session = Session.find_by(user_id: user_id, jti: jti, session_key: session_key)
      if session
        if session.status == "revoked"
          # Only cascade-revoke if session was revoked more than 30 seconds ago
          # (recent revocation is likely a concurrent refresh race, not token theft)
          if session.updated_at < 30.seconds.ago
            # TODO: enable when fixed
            # Session.where(user_id: user_id, session_key: session_key).update_all(status: "revoked")
          end
          render_error("unauthorized", "Session revoked", status: :unauthorized)
          return
        end

        if session.expires_at > Time.current
          # Ensure desktop token device_id matches persisted session device if provided
          if device_id_from_token.present?
            if session.device_id.blank? || session.device_id != device_id_from_token
              render_error("unauthorized", "Device mismatch", status: :unauthorized)
              return
            end
          end

          session.update(status: "revoked")
          new_session = Session.new(
            user_id: user_id,
            client_type: session.client_type,
            device_id: session.device_id
          )
          if new_session.save
            access_payload = {
              sub: user_id,
              jti: new_session.jti,
              session_key: new_session.session_key,
              exp: ACCESS_EXP_MIN.minutes.from_now.to_i
            }
            refresh_payload = {
              sub: user_id,
              jti: new_session.jti,
              session_key: new_session.session_key,
              exp: new_session.expires_at.to_i
            }
            if new_session.client_type == "desktop" && new_session.device_id.present?
              access_payload[:device_id] = new_session.device_id
              refresh_payload[:device_id] = new_session.device_id
            end

            access_token = JWTUtils.encode_access(access_payload)
            new_refresh_token = JWTUtils.encode_refresh(refresh_payload)
            set_auth_cookies(access_token, new_refresh_token)
            # return tokens in response body prefixed with "Bearer "
            render_success({ access_token: format_token(access_token), refresh_token: format_token(new_refresh_token) })
          else
            render_error("internal_error", "Failed to create new session", status: :internal_server_error)
          end
        else
          render_error("unauthorized", "Session expired or not found", status: :unauthorized)
        end
      else
        render_error("unauthorized", "Session not found", status: :unauthorized)
      end
    rescue JWT::DecodeError, JWT::ExpiredSignature
      render_error("unauthorized", "Invalid refresh token", status: :unauthorized)
    end
  end

  private

  def user_params
    params.require(:user).permit(:email, :password, :username)
  end

  def set_auth_cookies(access_token, refresh_token)
    cookies.encrypted[:access_token] = {
      value: access_token,
      httponly: true,
      secure: false,
      same_site: :none,
      expires: ACCESS_EXP_MIN.minutes.from_now
    }

    cookies.encrypted[:refresh_token] = {
      value: refresh_token,
      httponly: true,
      secure: false,
      same_site: :none,
      expires: REFRESH_EXP_DAYS.days.from_now
    }
  end

  # Prefix token strings returned in response body with "Bearer "
  def format_token(token)
    "Bearer #{token}"
  end
end
