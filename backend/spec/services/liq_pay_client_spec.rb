# frozen_string_literal: true

require "rails_helper"
require "base64"
require "digest/sha1"

RSpec.describe LiqPayClient do
  let(:public_key)  { "test_public_key" }
  let(:private_key) { "test_private_key" }

  around do |example|
    orig_pub  = ENV.fetch("LIQPAY_PUBLIC_KEY", nil)
    orig_priv = ENV.fetch("LIQPAY_PRIVATE_KEY", nil)
    orig_sand = ENV.fetch("LIQPAY_SANDBOX", nil)
    ENV["LIQPAY_PUBLIC_KEY"]  = public_key
    ENV["LIQPAY_PRIVATE_KEY"] = private_key
    ENV["LIQPAY_SANDBOX"]     = "0"
    example.run
  ensure
    orig_pub.nil?  ? ENV.delete("LIQPAY_PUBLIC_KEY")  : ENV["LIQPAY_PUBLIC_KEY"]  = orig_pub
    orig_priv.nil? ? ENV.delete("LIQPAY_PRIVATE_KEY") : ENV["LIQPAY_PRIVATE_KEY"] = orig_priv
    orig_sand.nil? ? ENV.delete("LIQPAY_SANDBOX")     : ENV["LIQPAY_SANDBOX"]     = orig_sand
  end

  let(:client) { described_class.new }

  describe "constants" do
    it "defines LIQPAY_API_URL as a frozen string" do
      expect(described_class::LIQPAY_API_URL).to be_a(String)
      expect(described_class::LIQPAY_API_URL).to be_frozen
      expect(described_class::LIQPAY_API_URL).to eq("https://www.liqpay.ua/api/request")
    end

    it "defines CHECKOUT_URL as a frozen string" do
      expect(described_class::CHECKOUT_URL).to be_a(String)
      expect(described_class::CHECKOUT_URL).to be_frozen
      expect(described_class::CHECKOUT_URL).to eq("https://www.liqpay.ua/api/3/checkout")
    end
  end

  describe ".new" do
    it "raises KeyError when LIQPAY_PUBLIC_KEY is unset" do
      ENV.delete("LIQPAY_PUBLIC_KEY")
      expect { described_class.new }.to raise_error(KeyError)
    end

    it "raises KeyError when LIQPAY_PRIVATE_KEY is unset" do
      ENV.delete("LIQPAY_PRIVATE_KEY")
      expect { described_class.new }.to raise_error(KeyError)
    end
  end

  describe "#checkout_params" do
    let(:params) do
      {
        "action"               => "subscribe",
        "amount"               => "199.00",
        "currency"             => "UAH",
        "description"          => "Lanehop Pro — monthly",
        "order_id"             => "order-abc-123",
        "subscribe_periodicity" => "month"
      }
    end

    subject(:result) { client.checkout_params(params) }

    it "returns a hash with :data, :signature, and :action_url keys" do
      expect(result).to include(:data, :signature, :action_url)
    end

    it "sets action_url to CHECKOUT_URL" do
      expect(result[:action_url]).to eq(described_class::CHECKOUT_URL)
    end

    it "encodes data as valid base64 JSON containing the merged params" do
      decoded = JSON.parse(Base64.strict_decode64(result[:data]))
      expect(decoded["version"]).to eq("3")
      expect(decoded["public_key"]).to eq(public_key)
      expect(decoded["action"]).to eq("subscribe")
      expect(decoded["order_id"]).to eq("order-abc-123")
    end

    it "merges sandbox=0 when LIQPAY_SANDBOX is 0" do
      decoded = JSON.parse(Base64.strict_decode64(result[:data]))
      expect(decoded["sandbox"]).to eq("0")
    end

    it "merges sandbox=1 when LIQPAY_SANDBOX is 1" do
      ENV["LIQPAY_SANDBOX"] = "1"
      decoded = JSON.parse(Base64.strict_decode64(client.checkout_params(params)[:data]))
      expect(decoded["sandbox"]).to eq("1")
    end

    it "produces a valid signature for the encoded data" do
      data      = result[:data]
      expected  = Base64.strict_encode64(Digest::SHA1.digest("#{private_key}#{data}#{private_key}"))
      expect(result[:signature]).to eq(expected)
    end

    it "does not include the private key in the returned hash" do
      flat = result.to_s
      expect(flat).not_to include(private_key)
    end

    it "does not include the private key in the decoded data blob" do
      decoded_str = Base64.strict_decode64(result[:data])
      expect(decoded_str).not_to include(private_key)
    end
  end

  describe "#valid_signature?" do
    let(:data) { Base64.strict_encode64({ order_id: "test-order" }.to_json) }
    let(:correct_signature) do
      Base64.strict_encode64(Digest::SHA1.digest("#{private_key}#{data}#{private_key}"))
    end

    it "returns true for a correctly signed payload" do
      expect(client.valid_signature?(data, correct_signature)).to be true
    end

    it "returns false for a tampered data blob" do
      tampered = Base64.strict_encode64({ order_id: "evil" }.to_json)
      expect(client.valid_signature?(tampered, correct_signature)).to be false
    end

    it "returns false for a tampered signature" do
      expect(client.valid_signature?(data, "not-a-valid-sig")).to be false
    end

    it "uses secure_compare (not ==) for timing-safe comparison" do
      # Verify the method delegates to ActiveSupport::SecurityUtils.secure_compare
      expect(ActiveSupport::SecurityUtils).to receive(:secure_compare).and_call_original
      client.valid_signature?(data, correct_signature)
    end
  end

  describe "#api_call" do
    let(:api_url) { "https://www.liqpay.ua/api/request" }

    it "POSTs form-urlencoded data + signature (regression: Hash body raised bytesize error)" do
      stub = stub_request(:post, api_url)
             .with(
               headers: { "Content-Type" => "application/x-www-form-urlencoded" },
             ) do |req|
               req.body.include?("data=") && req.body.include?("signature=")
             end
             .to_return(status: 200, body: { "result" => "ok" }.to_json)

      result = client.api_call("unsubscribe", "order_id" => "order-123")

      expect(result).to eq("result" => "ok")
      expect(stub).to have_been_requested
    end

    it "signs the data blob with the configured private key" do
      captured = nil
      stub_request(:post, api_url)
        .to_return(status: 200, body: "{}")
        .with { |req| captured = req.body; true }

      client.api_call("unsubscribe", "order_id" => "order-123")

      data = URI.decode_www_form(captured).to_h["data"]
      expected_sig = Base64.strict_encode64(Digest::SHA1.digest("#{private_key}#{data}#{private_key}"))
      expect(URI.decode_www_form(captured).to_h["signature"]).to eq(expected_sig)
    end
  end

  describe "#unsubscribe" do
    def stub_response(body)
      stub_request(:post, described_class::LIQPAY_API_URL).to_return(status: 200, body: body)
    end

    it "returns the response when LiqPay deactivates the subscription" do
      stub_response({ "result" => "ok", "status" => "unsubscribed" }.to_json)

      expect(client.unsubscribe("order-123")).to include("status" => "unsubscribed")
    end

    %w[payment_not_found payment_not_subscribed].each do |code|
      it "treats #{code} as already unsubscribed" do
        stub_response({ "status" => "error", "err_code" => code }.to_json)

        expect { client.unsubscribe("order-123") }.not_to raise_error
      end
    end

    [
      { "status" => "error", "err_code" => "err_access" },
      { "status" => "failure", "err_code" => "err_access" },
      { "result" => "error", "err_code" => "err_access" }
    ].each do |body|
      it "raises with the error code for #{body.except('err_code')}" do
        stub_response(body.to_json)

        expect { client.unsubscribe("order-123") }
          .to raise_error(described_class::UnsubscribeError, /err_access/)
      end
    end

    it "raises when the response is not JSON" do
      stub_response("<html>maintenance</html>")

      expect { client.unsubscribe("order-123") }.to raise_error(described_class::UnsubscribeError)
    end
  end

  describe "#decode" do
    it "round-trips a hash: decode(Base64.strict_encode64(hash.to_json)) == hash with string keys" do
      original = { "order_id" => "test-123", "status" => "subscribed" }
      encoded  = Base64.strict_encode64(original.to_json)
      expect(client.decode(encoded)).to eq(original)
    end

    it "returns string keys (not symbol keys)" do
      encoded = Base64.strict_encode64({ order_id: "x" }.to_json)
      result  = client.decode(encoded)
      expect(result.keys.first).to be_a(String)
    end
  end

  describe "signature scheme correctness" do
    it "uses strict_encode64 (no newlines, not plain encode64)" do
      data      = Base64.strict_encode64("some payload data".to_json)
      signature = Base64.strict_encode64(Digest::SHA1.digest("#{private_key}#{data}#{private_key}"))
      expect(client.valid_signature?(data, signature)).to be true
    end

    it "uses raw .digest (binary) not .hexdigest — signature matches official SDK formula" do
      data           = Base64.strict_encode64({ foo: "bar" }.to_json)
      raw_sig        = Base64.strict_encode64(Digest::SHA1.digest("#{private_key}#{data}#{private_key}"))
      hexdigest_sig  = Base64.strict_encode64(Digest::SHA1.hexdigest("#{private_key}#{data}#{private_key}"))

      expect(client.valid_signature?(data, raw_sig)).to be true
      expect(client.valid_signature?(data, hexdigest_sig)).to be false
    end
  end
end
