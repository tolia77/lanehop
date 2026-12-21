# frozen_string_literal: true

require "rails_helper"

RSpec.describe Paginatable do
  # ---------------------------------------------------------------------------
  # Minimal host class
  # ---------------------------------------------------------------------------
  # We need an object that:
  #   1. includes Paginatable (which is `extend ActiveSupport::Concern`)
  #   2. exposes a settable `params` readable by the concern's private methods
  #   3. makes the private `paginate` method accessible from tests
  # ---------------------------------------------------------------------------
  let(:host_class) do
    Class.new do
      include Paginatable

      attr_accessor :params

      def initialize(params = {})
        @params = params
      end

      # Expose the private method publicly so specs can call it without send.
      def paginate_public(scope)
        paginate(scope)
      end
    end
  end

  # ---------------------------------------------------------------------------
  # Helpers
  # ---------------------------------------------------------------------------

  def host(params = {})
    host_class.new(params)
  end

  # ---------------------------------------------------------------------------
  # defaults: no page/per_page supplied
  # ---------------------------------------------------------------------------

  describe "#paginate defaults" do
    it "returns page 1 and per_page 25 in meta when no params supplied" do
      result = host.paginate_public(User.all)

      expect(result[:meta][:page]).to eq 1
      expect(result[:meta][:per_page]).to eq 25
    end

    it "limits results to 25 records (DEFAULT_PER_PAGE) regardless of scope size" do
      create_list(:user, 30)

      result = host.paginate_public(User.all)

      expect(result[:records].count).to be <= 25
    end

    it "includes total equal to the full scope count" do
      create_list(:user, 5)

      total  = User.count
      result = host.paginate_public(User.all)

      expect(result[:meta][:total]).to eq total
    end
  end

  # ---------------------------------------------------------------------------
  # per_page clamp
  # ---------------------------------------------------------------------------

  describe "#paginate per_page clamping" do
    it "clamps per_page=999 to MAX_PER_PAGE (100)" do
      result = host(per_page: 999).paginate_public(User.all)

      expect(result[:meta][:per_page]).to eq Paginatable::MAX_PER_PAGE
    end

    it "clamps per_page=0 up to 1" do
      result = host(per_page: 0).paginate_public(User.all)

      expect(result[:meta][:per_page]).to eq 1
    end

    it "clamps negative per_page up to 1" do
      result = host(per_page: -5).paginate_public(User.all)

      expect(result[:meta][:per_page]).to eq 1
    end

    it "respects a per_page within the valid range" do
      result = host(per_page: 10).paginate_public(User.all)

      expect(result[:meta][:per_page]).to eq 10
    end
  end

  # ---------------------------------------------------------------------------
  # page floor
  # ---------------------------------------------------------------------------

  describe "#paginate page floor" do
    it "floors page=0 to 1" do
      result = host(page: 0).paginate_public(User.all)

      expect(result[:meta][:page]).to eq 1
    end

    it "floors negative page to 1" do
      result = host(page: -3).paginate_public(User.all)

      expect(result[:meta][:page]).to eq 1
    end
  end

  # ---------------------------------------------------------------------------
  # page offset (page > 1 returns the correct slice)
  # ---------------------------------------------------------------------------

  describe "#paginate offset slicing" do
    it "returns the second page slice with the correct records and meta" do
      # Create 6 users so with per_page=3 we get 2 full pages.
      users = create_list(:user, 6)

      scope   = User.order(:created_at)
      all_ids = scope.pluck(:id)

      page1 = host(page: 1, per_page: 3).paginate_public(scope)
      page2 = host(page: 2, per_page: 3).paginate_public(scope)

      expect(page1[:records].map(&:id)).to eq all_ids[0..2]
      expect(page2[:records].map(&:id)).to eq all_ids[3..5]

      expect(page2[:meta][:page]).to eq 2
      expect(page2[:meta][:per_page]).to eq 3
      expect(page2[:meta][:total]).to eq all_ids.size
    end

    it "returns an empty records set when page is beyond the available data" do
      create_list(:user, 2)

      result = host(page: 99, per_page: 25).paginate_public(User.all)

      expect(result[:records].count).to eq 0
    end
  end
end
