# frozen_string_literal: true

# Standard API response envelope for all REST endpoints.
#
#   success: { data:, meta:, error: nil }
#   error:   { data: nil, meta: nil, error: { code:, message:, details: } }
#
# `data` is serialized by the caller (serializer / SerializableResource / as_json);
# this concern only owns the envelope, not the serialization mechanism.
module ApiResponders
  extend ActiveSupport::Concern

  def render_success(data = nil, meta: nil, status: :ok)
    render json: { data: data, meta: meta, error: nil }, status: status
  end

  def render_error(code, message, details: {}, status:)
    render json: { data: nil, meta: nil,
                   error: { code: code, message: message, details: details } },
           status: status
  end
end
