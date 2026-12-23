module ApplicationCable
  class Channel < ActionCable::Channel::Base
    private

    # Same as in Rails, except that the messages of one stream are sent one at a time, in order.
    def worker_pool_stream_handler(broadcasting, user_handler, coder: nil)
      handler = stream_handler(broadcasting, user_handler, coder: coder)
      order = Concurrent::SerializedExecution.new
      pool = connection.worker_pool

      lambda do |message|
        order.post(pool.executor) { pool.invoke(handler, :call, message, connection: connection) }
      end
    end
  end
end
