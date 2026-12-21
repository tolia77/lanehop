# frozen_string_literal: true

require "rails_helper"

RSpec.describe ApiResponders, type: :controller do
  controller(ActionController::API) do
    include ApiResponders

    def single   = render_success({ id: 1 })
    def collection = render_success([{ id: 1 }], meta: { page: 1, per_page: 25, total: 1 })
    def made      = render_success({ id: 1 }, status: :created)
    def empty     = render_success
    def boom      = render_error("teapot", "I'm a teapot", details: { foo: "bar" }, status: :unprocessable_content)
    def boom_bare = render_error("nope", "No good", status: :forbidden)
  end

  before do
    routes.draw do
      get "single"     => "anonymous#single"
      get "collection" => "anonymous#collection"
      get "made"       => "anonymous#made"
      get "empty"      => "anonymous#empty"
      get "boom"       => "anonymous#boom"
      get "boom_bare"  => "anonymous#boom_bare"
    end
  end

  def body = JSON.parse(response.body)

  it "wraps a single resource with null meta and null error" do
    get :single
    expect(response).to have_http_status(:ok)
    expect(body).to eq("data" => { "id" => 1 }, "meta" => nil, "error" => nil)
  end

  it "wraps a collection with meta" do
    get :collection
    expect(body["data"]).to eq([{ "id" => 1 }])
    expect(body["meta"]).to eq("page" => 1, "per_page" => 25, "total" => 1)
    expect(body["error"]).to be_nil
  end

  it "honors a custom success status" do
    get :made
    expect(response).to have_http_status(:created)
  end

  it "renders null data when given no payload" do
    get :empty
    expect(body).to eq("data" => nil, "meta" => nil, "error" => nil)
  end

  it "wraps an error with code, message, details and the given status" do
    get :boom
    expect(response).to have_http_status(:unprocessable_content)
    expect(body).to eq(
      "data" => nil, "meta" => nil,
      "error" => { "code" => "teapot", "message" => "I'm a teapot", "details" => { "foo" => "bar" } }
    )
  end

  it "defaults error details to an empty object" do
    get :boom_bare
    expect(body["error"]).to eq("code" => "nope", "message" => "No good", "details" => {})
  end
end
