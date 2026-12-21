FactoryBot.define do
  factory :permissions_group do
    association :user
    see_screen       { false }
    access_mouse     { false }
    access_keyboard  { false }
    access_terminal  { false }
    manage_power     { false }
    access_clipboard { false }
    files_read       { false }
    files_write      { false }
  end
end
