# frozen_string_literal: true

require "rails_helper"

RSpec.describe JWTUtils do
  # Sanity check: both secrets must be set (the test env loads .env.development
  # which provides JWT_ACCESS_SECRET and JWT_REFRESH_SECRET).
  before(:all) do
    raise "JWT_ACCESS_SECRET not set in test env"  if ENV["JWT_ACCESS_SECRET"].blank?
    raise "JWT_REFRESH_SECRET not set in test env" if ENV["JWT_REFRESH_SECRET"].blank?
    raise "JWT secrets must differ for cross-secret isolation tests" if
      ENV["JWT_ACCESS_SECRET"] == ENV["JWT_REFRESH_SECRET"]
  end

  let(:sample_payload) do
    {
      "sub"         => SecureRandom.uuid,
      "jti"         => SecureRandom.uuid,
      "session_key" => SecureRandom.uuid,
      "exp"         => 10.minutes.from_now.to_i
    }
  end

  # -----------------------------------------------------------------------
  # encode_access / decode_access round-trip
  # -----------------------------------------------------------------------
  describe ".encode_access / .decode_access" do
    it "round-trips the payload preserving all claims" do
      token = described_class.encode_access(sample_payload)
      decoded, _header = described_class.decode_access(token)

      expect(decoded["sub"]).to eq(sample_payload["sub"])
      expect(decoded["jti"]).to eq(sample_payload["jti"])
      expect(decoded["session_key"]).to eq(sample_payload["session_key"])
      expect(decoded["exp"]).to eq(sample_payload["exp"])
    end

    it "returns a non-blank JWT string" do
      token = described_class.encode_access(sample_payload)
      expect(token).to be_a(String)
      expect(token.split(".").length).to eq(3)
    end
  end

  # -----------------------------------------------------------------------
  # encode_refresh / decode_refresh round-trip
  # -----------------------------------------------------------------------
  describe ".encode_refresh / .decode_refresh" do
    it "round-trips the payload preserving all claims" do
      token = described_class.encode_refresh(sample_payload)
      decoded, _header = described_class.decode_refresh(token)

      expect(decoded["sub"]).to eq(sample_payload["sub"])
      expect(decoded["jti"]).to eq(sample_payload["jti"])
      expect(decoded["session_key"]).to eq(sample_payload["session_key"])
      expect(decoded["exp"]).to eq(sample_payload["exp"])
    end
  end

  # -----------------------------------------------------------------------
  # Cross-secret isolation (key security property)
  # -----------------------------------------------------------------------
  describe "cross-secret isolation" do
    it "rejects an access token when passed to decode_refresh" do
      access_token = described_class.encode_access(sample_payload)

      expect { described_class.decode_refresh(access_token) }
        .to raise_error(JWT::DecodeError)
    end

    it "rejects a refresh token when passed to decode_access" do
      refresh_token = described_class.encode_refresh(sample_payload)

      expect { described_class.decode_access(refresh_token) }
        .to raise_error(JWT::DecodeError)
    end
  end

  # -----------------------------------------------------------------------
  # Expired token
  # -----------------------------------------------------------------------
  describe "expired token" do
    let(:expired_payload) do
      sample_payload.merge("exp" => 1.minute.ago.to_i)
    end

    it "raises JWT::ExpiredSignature when decoding an expired access token" do
      token = described_class.encode_access(expired_payload)

      expect { described_class.decode_access(token) }
        .to raise_error(JWT::ExpiredSignature)
    end

    it "raises JWT::ExpiredSignature when decoding an expired refresh token" do
      token = described_class.encode_refresh(expired_payload)

      expect { described_class.decode_refresh(token) }
        .to raise_error(JWT::ExpiredSignature)
    end
  end

  # -----------------------------------------------------------------------
  # Tampered / garbage token
  # -----------------------------------------------------------------------
  describe "tampered or garbage token" do
    it "raises JWT::DecodeError for a garbage string passed to decode_access" do
      expect { described_class.decode_access("not.a.jwt") }
        .to raise_error(JWT::DecodeError)
    end

    it "raises JWT::DecodeError for a garbage string passed to decode_refresh" do
      expect { described_class.decode_refresh("not.a.jwt") }
        .to raise_error(JWT::DecodeError)
    end

    it "raises JWT::DecodeError when the signature is tampered (access token)" do
      token = described_class.encode_access(sample_payload)
      # Flip the last character of the signature segment to corrupt it
      parts = token.split(".")
      parts[-1] = parts[-1][0..-2] + (parts[-1][-1] == "a" ? "b" : "a")
      tampered = parts.join(".")

      expect { described_class.decode_access(tampered) }
        .to raise_error(JWT::DecodeError)
    end

    it "raises JWT::DecodeError when the signature is tampered (refresh token)" do
      token = described_class.encode_refresh(sample_payload)
      parts = token.split(".")
      parts[-1] = parts[-1][0..-2] + (parts[-1][-1] == "a" ? "b" : "a")
      tampered = parts.join(".")

      expect { described_class.decode_refresh(tampered) }
        .to raise_error(JWT::DecodeError)
    end
  end

  # -----------------------------------------------------------------------
  # Algorithm enforcement (HS256)
  # -----------------------------------------------------------------------
  describe "algorithm enforcement" do
    it "encodes with HS256 (header alg claim)" do
      token  = described_class.encode_access(sample_payload)
      _data, header = described_class.decode_access(token)
      expect(header["alg"]).to eq("HS256")
    end
  end
end
