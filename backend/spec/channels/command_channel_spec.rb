require 'rails_helper'

RSpec.describe CommandChannel, type: :channel do
  let(:owner) { create(:user) }
  let(:shared_user) { create(:user) }
  let(:device) { create(:device, user: owner) }

  context 'web client' do
    before do
      stub_connection current_user: current_user, client_type: 'web', target_device: device
    end

    context 'as owner' do
      let(:current_user) { owner }

      it 'forwards any command to device stream' do
        subscribe
        expect(ActionCable.server).to receive(:broadcast).with(
          "device_#{device.id}", hash_including(command: 'terminal.execute')
        )
        perform :receive, { 'command' => 'terminal.execute', 'payload' => { 'cmd' => 'dir' }, 'id' => '1' }
      end

      it 'forwards webrtc.offer to device stream' do
        subscribe
        expect(ActionCable.server).to receive(:broadcast).with(
          "device_#{device.id}", hash_including(command: 'webrtc.offer')
        )
        perform :receive, { 'command' => 'webrtc.offer', 'payload' => { 'sdp' => 'v=0...' }, 'id' => '1' }
      end

      it 'subscribes to owner stream to receive screen data' do
        subscribe
        expect(subscription).to be_confirmed
        expect(subscription).to have_stream_for("user_#{owner.id}_to_#{device.id}")
      end
    end

    context 'as shared user without permissions' do
      let(:current_user) { shared_user }

      it 'blocks disallowed command' do
        pg = create(:permissions_group, user: owner)
        create(:device_share, user: shared_user, device: device, permissions_group: pg)
        subscribe
        expect(ActionCable.server).not_to receive(:broadcast)
        perform :receive, { 'command' => 'terminal.execute', 'payload' => { 'cmd' => 'ls' }, 'id' => '1' }
      end

      it 'allows allowed command based on permissions' do
        pg = create(:permissions_group, user: owner, access_keyboard: true)
        create(:device_share, user: shared_user, device: device, permissions_group: pg)
        subscribe
        expect(ActionCable.server).to receive(:broadcast).with(
          "device_#{device.id}", hash_including(command: 'keyboard.press')
        )
        perform :receive, { 'command' => 'keyboard.press', 'payload' => { 'key' => 'A' }, 'id' => '2' }
      end

      it 'relays permitted input while another viewer holds the peer connection' do
        pg = create(:permissions_group, user: owner, see_screen: true, access_mouse: true)
        create(:device_share, user: shared_user, device: device, permissions_group: pg)
        sent = []
        allow(ActionCable.server).to receive(:broadcast) { |stream, message| sent << [ stream, message ] }

        stub_connection current_user: owner, client_type: 'web', target_device: device
        subscribe
        perform :receive, { 'command' => 'webrtc.offer', 'payload' => { 'sdp' => 'v=0' }, 'id' => '1' }

        stub_connection current_user: shared_user, client_type: 'web', target_device: device
        subscribe
        perform :receive, { 'command' => 'mouse.move', 'payload' => { 'X' => 1, 'Y' => 2 }, 'id' => '2' }
        perform :receive, { 'command' => 'keyboard.keyDown', 'payload' => { 'Key' => 65 }, 'id' => '3' }

        expect(sent.map { |stream, message| [ stream, message[:command] ] }).to eq(
          [ [ "device_#{device.id}", 'webrtc.offer' ], [ "device_#{device.id}", 'mouse.move' ] ]
        )
        expect(sent.last.last).to include(from: shared_user.username, payload: { 'X' => 1, 'Y' => 2 })
      end

      it 'allows audio.start based on see_screen permission' do
        pg = create(:permissions_group, user: owner, see_screen: true)
        create(:device_share, user: shared_user, device: device, permissions_group: pg)
        subscribe
        expect(ActionCable.server).to receive(:broadcast).with(
          "device_#{device.id}", hash_including(command: 'audio.start')
        )
        perform :receive, { 'command' => 'audio.start', 'payload' => {}, 'id' => '3' }
      end

      it 'blocks audio.start without see_screen permission' do
        pg = create(:permissions_group, user: owner)
        create(:device_share, user: shared_user, device: device, permissions_group: pg)
        subscribe
        expect(ActionCable.server).not_to receive(:broadcast)
        perform :receive, { 'command' => 'audio.start', 'payload' => {}, 'id' => '4' }
      end

      it 'allows audio.stop based on see_screen permission' do
        pg = create(:permissions_group, user: owner, see_screen: true)
        create(:device_share, user: shared_user, device: device, permissions_group: pg)
        subscribe
        expect(ActionCable.server).to receive(:broadcast).with(
          "device_#{device.id}", hash_including(command: 'audio.stop')
        )
        perform :receive, { 'command' => 'audio.stop', 'payload' => {}, 'id' => '5' }
      end

      it 'blocks audio.stop without see_screen permission' do
        pg = create(:permissions_group, user: owner)
        create(:device_share, user: shared_user, device: device, permissions_group: pg)
        subscribe
        expect(ActionCable.server).not_to receive(:broadcast)
        perform :receive, { 'command' => 'audio.stop', 'payload' => {}, 'id' => '6' }
      end

      it 'subscribes to owner stream to receive screen data' do
        pg = create(:permissions_group, user: owner, see_screen: true)
        create(:device_share, user: shared_user, device: device, permissions_group: pg)
        subscribe
        expect(subscription).to be_confirmed
        expect(subscription).to have_stream_for("user_#{owner.id}_to_#{device.id}")
      end
    end

    describe 'webrtc.offer permission snapshot (Task 4)' do
      let(:current_user) { owner }

      it 'attaches an all-true snapshot for the owner' do
        stub_connection current_user: owner, client_type: 'web', target_device: device
        subscribe

        expect(ActionCable.server).to receive(:broadcast).with(
          "device_#{device.id}",
          hash_including(
            command: 'webrtc.offer',
            permissions: hash_including(
              see_screen: true, access_mouse: true, access_keyboard: true,
              access_terminal: true, manage_power: true,
              access_clipboard: true, files_read: true, files_write: true
            )
          )
        )
        perform :receive, { 'command' => 'webrtc.offer', 'payload' => { 'sdp' => 'v=0' }, 'id' => '1' }
      end

      it 'attaches the shared permissions snapshot for a recipient' do
        pg = create(:permissions_group, user: owner, see_screen: true, access_clipboard: true, files_read: true)
        create(:device_share, user: shared_user, device: device, permissions_group: pg)
        stub_connection current_user: shared_user, client_type: 'web', target_device: device
        subscribe

        expect(ActionCable.server).to receive(:broadcast).with(
          "device_#{device.id}",
          hash_including(
            command: 'webrtc.offer',
            permissions: hash_including(
              see_screen: true, access_clipboard: true, files_read: true,
              files_write: false, access_terminal: false
            )
          )
        )
        perform :receive, { 'command' => 'webrtc.offer', 'payload' => { 'sdp' => 'v=0' }, 'id' => '2' }
      end
    end
  end

  context 'desktop client' do
    before do
      stub_connection current_user: owner, client_type: 'desktop', current_device: device
    end

    it 'forwards screen.frame as-is to user stream' do
      subscribe
      data = {
        'command' => 'screen.frame',
        'payload' => { 'image' => '...binary...', 'isFull' => true }
      }
      expect(ActionCable.server).to receive(:broadcast).with(
        "user_#{owner.id}_to_#{device.id}", data
      )
      perform :receive, data
    end

    it 'forwards screen.frame_batch as-is to user stream' do
      subscribe
      data = {
        'command' => 'screen.frame_batch',
        'payload' => {
          'regions' => [
            { 'image' => '...bin1...', 'isFull' => false, 'x' => 10, 'y' => 20, 'width' => 100, 'height' => 50 },
            { 'image' => '...bin2...', 'isFull' => false, 'x' => 120, 'y' => 70, 'width' => 80, 'height' => 40 }
          ]
        }
      }
      expect(ActionCable.server).to receive(:broadcast).with(
        "user_#{owner.id}_to_#{device.id}", data
      )
      perform :receive, data
    end

    it 'forwards webrtc.answer to user stream' do
      subscribe
      data = {
        'command' => 'webrtc.answer',
        'payload' => { 'sdp' => 'v=0...' }
      }
      expect(ActionCable.server).to receive(:broadcast).with(
        "user_#{owner.id}_to_#{device.id}", data
      )
      perform :receive, data
    end

    it 'relays webrtc.audio_status to user stream verbatim' do
      subscribe
      data = {
        'command' => 'webrtc.audio_status',
        'payload' => { 'state' => 'unavailable', 'reason' => 'error' }
      }
      expect(ActionCable.server).to receive(:broadcast).with(
        "user_#{owner.id}_to_#{device.id}", data
      )
      perform :receive, data
    end

    it 'forwards webrtc.ice_candidate to user stream' do
      subscribe
      data = {
        'command' => 'webrtc.ice_candidate',
        'payload' => { 'candidate' => 'candidate:...' }
      }
      expect(ActionCable.server).to receive(:broadcast).with(
        "user_#{owner.id}_to_#{device.id}", data
      )
      perform :receive, data
    end

    describe '#handle_desktop_message AI-tool routing via CommandBridge' do
      # Desktop wire collapses to a single `id` field. CommandChannel routes a
      # response to CommandBridge.deliver iff that id is in the pending-call
      # registry; otherwise it broadcasts to the operator like any other reply.
      let(:tool_id) { SecureRandom.uuid }

      it 'routes responses whose id is in CommandBridge.has_pending? through deliver and skips the user broadcast' do
        subscribe
        allow(CommandBridge).to receive(:has_pending?).and_return(true)
        # build_response_payload deep-symbolises result keys so AI tool
        # parse_response methods can dig with symbols.
        expect(CommandBridge).to receive(:deliver).with(
          tool_id,
          hash_including(id: tool_id, status: 'ok', result: { stdout: 'hi' })
        )
        expect(ActionCable.server).not_to receive(:broadcast)

        perform :receive, {
          'command' => 'terminal.runCommand',
          'id'      => tool_id,
          'status'  => 'ok',
          'result'  => { 'stdout' => 'hi' }
        }
      end

      it 'forwards plain (non-tool) command responses to broadcast_to_user as before (regression guard)' do
        subscribe
        allow(CommandBridge).to receive(:has_pending?).and_return(false)
        expect(CommandBridge).not_to receive(:deliver)
        expect(ActionCable.server).to receive(:broadcast).with(
          "user_#{owner.id}_to_#{device.id}",
          hash_including(id: 'web-msg-2', status: 'ok')
        )

        perform :receive, {
          'command' => 'terminal.execute',
          'id'      => 'web-msg-2',
          'status'  => 'ok'
        }
      end

      it 'does not route heartbeats through CommandBridge' do
        subscribe
        expect(CommandBridge).not_to receive(:deliver)
        perform :receive, { 'command' => 'heartbeat' }
      end
    end
  end
end
