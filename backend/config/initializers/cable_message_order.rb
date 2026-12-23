# frozen_string_literal: true

require "action_cable"

# Both cable adapters we use (async and Solid Cable) call subscribers through the event loop, which
# runs its tasks on several threads. Two broadcasts sent close together could then swap, before
# ApplicationCable::Channel puts them in order. This runs the tasks one at a time, for all
# connections together. They are short: they pass a message on to the worker pool, or subscribe,
# which takes one database query with Solid Cable.
module OrderedEventLoop
  def initialize
    super
    @task_order = Concurrent::SerializedExecution.new
  end

  def post(task = nil, &block)
    task ||= block
    spawn
    @task_order.post(@executor) { task.call }
  end
end

ActionCable::Connection::StreamEventLoop.prepend(OrderedEventLoop)
