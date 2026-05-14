# frozen_string_literal: true

class ScenarioSerializer < ActiveModel::Serializer
  attributes :id, :name, :description, :command_steps,
             :pinned_device_id, :is_shared, :created_via_ai,
             :user_id, :owner_email, :created_at, :updated_at

  # D-10: each step in command_steps already carries `classified_intent_at_save`
  # from the model `before_save`; ScenariosController#create/update merges in
  # `verdict_at_save` (in-memory, not persisted) before passing to this serializer.
  def owner_email
    object.user&.email
  end
end
