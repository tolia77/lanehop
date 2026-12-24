import { ChunkHeader } from "./ChunkHeader";
import type { DownloadTransfer } from "src/pages/DeviceControl/services/transfer/DownloadTransfer";

/**
 * Frontend-side binary-channel handler for `files-data`.
 *
 * Chunk router: maintains a `Map<transferId, DownloadTransfer>` and dispatches
 * each incoming binary chunk to the matching DownloadTransfer's `onChunk`
 * method. Chunks for unknown transfer ids (e.g. post-cancel race -- the
 * desktop's send loop may not have observed the cancel yet) are silently
 * dropped. This is normal and load-bearing for the cancel-discard contract.
 * The exception is a download that is just starting: its first chunks can
 * arrive before its id is known, see expectDownload.
 *
 * Non-binary (string) messages are rejected with a warning; the channel is
 * binary-only by protocol.
 *
 * Backpressure on the receive path is handled entirely by the desktop: the
 * browser only receives chunks that already passed the desktop's HIGH_WATER /
 * LOW_WATER throttle, so no browser-side bufferedAmount handling is needed
 * here. The send path (uploads) uses W3C bufferedAmountLowThreshold +
 * bufferedamountlow event in createRunUpload.
 */
export class FilesDataChannel {
  private readonly dc: RTCDataChannel;
  private readonly downloads = new Map<number, DownloadTransfer>();
  /** Chunks of unknown transfers while a download is starting; null otherwise. */
  private early: ArrayBuffer[] | null = null;

  constructor(dc: RTCDataChannel) {
    this.dc = dc;
    dc.binaryType = "arraybuffer";
    dc.addEventListener("message", this.onMessage);
  }

  /**
   * Call before asking the desktop to begin a download. From then on chunks of
   * unknown transfers are kept: files-ctl and files-data are separate streams
   * with no order between them, so the first chunks can overtake the response
   * that carries the transfer id. Ends with registerDownload, or with
   * stopExpectingDownload when the download does not begin.
   */
  expectDownload(): void {
    this.early = [];
  }

  stopExpectingDownload(): void {
    this.early = null;
  }

  /**
   * Register a DownloadTransfer to receive chunks for `transferId`, starting
   * with those that arrived since expectDownload.
   */
  registerDownload(transferId: number, transfer: DownloadTransfer): void {
    this.downloads.set(transferId, transfer);
    const early = this.early ?? [];
    this.early = null;
    for (const chunk of early) this.route(chunk);
  }

  /**
   * Unregister a DownloadTransfer. Safe to call after cancel/finalize; further
   * chunks for this id will be silently dropped (cancel-race coverage).
   * Idempotent.
   */
  unregisterDownload(transferId: number): void {
    this.downloads.delete(transferId);
  }

  private onMessage = (ev: MessageEvent): void => {
    if (!(ev.data instanceof ArrayBuffer)) {
      console.warn("[files-data] unexpected non-binary message");
      return;
    }
    if (ev.data.byteLength < ChunkHeader.SIZE) {
      console.warn(`[files-data] chunk too short: ${ev.data.byteLength} bytes`);
      return;
    }
    this.route(ev.data);
  };

  private route(chunk: ArrayBuffer): void {
    const header = ChunkHeader.read(chunk);
    const transfer = this.downloads.get(header.transferId);
    if (!transfer) {
      // Post-cancel race or unknown transfer; dropped unless a download is starting.
      this.early?.push(chunk);
      return;
    }
    transfer.onChunk(header, chunk.slice(ChunkHeader.SIZE));
  }

  /**
   * Detach the message listener and clear the router map. Does not close the
   * underlying data channel -- a frontend-initiated dc.close() is not observed
   * by the SIPSorcery desktop peer, so channel lifecycle is driven by
   * pc.close() on the RTCPeerConnection.
   */
  dispose(): void {
    this.dc.removeEventListener("message", this.onMessage);
    this.downloads.clear();
    this.early = null;
  }
}
