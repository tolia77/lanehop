require "rails_helper"

RSpec.describe PermissionsGroup, type: :model do
  let(:user) { create(:user) }

  it "defaults all permission booleans to false" do
    pg = PermissionsGroup.create!(user: user, name: "blank")
    expect(pg.access_clipboard).to eq(false)
    expect(pg.files_read).to eq(false)
    expect(pg.files_write).to eq(false)
  end

  it "does not respond to the removed see_system_info attribute" do
    pg = PermissionsGroup.new(user: user)
    expect(pg).not_to respond_to(:see_system_info)
  end
end
