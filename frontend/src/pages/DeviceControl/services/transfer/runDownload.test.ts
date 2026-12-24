import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { FilesChannelClient } from "src/pages/DeviceControl/services/files/FilesChannelClient";
import { FilesDataChannel } from "src/pages/DeviceControl/services/files/FilesDataChannel";
import { createRunDownload } from "./runDownload";
import { TransferQueue } from "./TransferQueue";
import type { TransferItem } from "./types";

/** The two channels to the device. Nothing orders one against the other. */
class FakeChannel extends EventTarget {
  readyState = "open";
  binaryType = "";
  sent: { id: string; command: string }[] = [];
  send(text: string) {
    this.sent.push(JSON.parse(text));
  }
  receive(data: unknown) {
    this.dispatchEvent(new MessageEvent("message", { data }));
  }
}

const ID = 7;

function setup() {
  const ctl = new FakeChannel();
  const data = new FakeChannel();
  const client = new FilesChannelClient(ctl as unknown as RTCDataChannel);
  const chunks = new FilesDataChannel(data as unknown as RTCDataChannel);
  const onSuccess = vi.fn();
  const queue = new TransferQueue(
    async () => {},
    createRunDownload({
      getRequest: () => client.request.bind(client),
      getFilesClient: () => client,
      getFilesDataChannel: () => chunks,
      onSuccess,
    }),
  );
  queue.enqueue({
    id: "row",
    name: "a.txt",
    size: 6,
    direction: "download",
    parentPath: "/tmp",
    state: "queued",
    bytesSoFar: 0,
  } as TransferItem);

  return {
    queue,
    onSuccess,
    commands: () => ctl.sent.map((m) => m.command),
    state: () => queue.getSnapshot().items[0].state,
    answer: (size = 6) =>
      ctl.receive(
        JSON.stringify({
          id: ctl.sent[0].id,
          status: "success",
          result: { transferId: ID, size, name: "a.txt" },
        }),
      ),
    refuse: () =>
      ctl.receive(
        JSON.stringify({
          id: ctl.sent[0].id,
          status: "error",
          error: { code: "NOT_FOUND", message: "gone" },
        }),
      ),
    event: (command: string, payload: object) =>
      ctl.receive(JSON.stringify({ status: "event", command, payload })),
    complete: (totalBytes = 6) =>
      ctl.receive(
        JSON.stringify({
          status: "event",
          command: "files.download.complete",
          payload: { transferId: ID, totalBytes },
        }),
      ),
    chunk: (seq: number, offset: number, text: string, transferId = ID) => {
      const body = new TextEncoder().encode(text);
      const buffer = new ArrayBuffer(16 + body.length);
      const view = new DataView(buffer);
      view.setUint32(0, transferId, true);
      view.setUint32(4, seq, true);
      view.setBigUint64(8, BigInt(offset), true);
      new Uint8Array(buffer, 16).set(body);
      data.receive(buffer);
    },
  };
}

/** Lets promises settle and the 100 ms cancel poll run. */
const settle = () => vi.advanceTimersByTimeAsync(250);

describe("runDownload", () => {
  let saved: Blob[];

  beforeEach(() => {
    vi.useFakeTimers();
    saved = [];
    vi.stubGlobal(
      "URL",
      Object.assign(URL, {
        createObjectURL: (blob: Blob) => {
          saved.push(blob);
          return "blob:test";
        },
        revokeObjectURL: () => {},
      }),
    );
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => {});
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  const savedText = async () => {
    expect(saved).toHaveLength(1);
    vi.useRealTimers();
    return new Promise<string>((resolve) => {
      const reader = new FileReader();
      reader.onload = () => resolve(reader.result as string);
      reader.readAsText(saved[0]);
    });
  };

  it("saves a file that arrives in the usual order", async () => {
    const t = setup();
    t.answer();
    await settle();
    t.chunk(0, 0, "abc");
    t.chunk(1, 3, "def");
    t.complete();
    await settle();

    expect(t.state()).toBe("completed");
    expect(await savedText()).toBe("abcdef");
  });

  it("keeps data that arrives before the answer", async () => {
    const t = setup();
    t.chunk(0, 0, "abc");
    t.answer();
    await settle();
    t.chunk(1, 3, "def");
    t.complete();
    await settle();

    expect(t.state()).toBe("completed");
    expect(t.commands()).not.toContain("files.transfer.cancel");
    expect(await savedText()).toBe("abcdef");
  });

  it("does not save an empty file when all data arrives before the answer", async () => {
    const t = setup();
    t.chunk(0, 0, "abcdef");
    t.answer();
    await settle();
    t.complete();
    await settle();

    expect(t.state()).toBe("completed");
    expect(await savedText()).toBe("abcdef");
  });

  it("waits for data that arrives after the completion", async () => {
    const t = setup();
    t.answer();
    await settle();
    t.chunk(0, 0, "abc");
    t.complete();
    await settle();
    expect(t.state()).toBe("active");
    expect(saved).toHaveLength(0);

    t.chunk(1, 3, "def");
    await settle();
    expect(t.state()).toBe("completed");
    expect(await savedText()).toBe("abcdef");
  });

  it("ends when even the completion arrives before the answer", async () => {
    const t = setup();
    t.chunk(0, 0, "abcdef");
    t.complete();
    t.answer();
    await settle();

    expect(t.state()).toBe("completed");
    expect(await savedText()).toBe("abcdef");
  });

  it("reports an error that arrives before the answer", async () => {
    const t = setup();
    t.event("files.transfer.error", {
      transferId: ID,
      error: { code: "IO_ERROR", message: "disk" },
    });
    t.answer();
    await settle();

    expect(t.state()).toBe("failed");
    expect(saved).toHaveLength(0);
  });

  it("completes an empty file", async () => {
    const t = setup();
    t.answer(0);
    await settle();
    t.complete(0);
    await settle();

    expect(t.state()).toBe("completed");
    expect(await savedText()).toBe("");
  });

  it("ignores data of an earlier download", async () => {
    const t = setup();
    t.chunk(9, 300, "old", ID - 1);
    t.answer();
    await settle();
    t.chunk(0, 0, "abcdef");
    t.chunk(10, 303, "old", ID - 1);
    t.complete();
    await settle();

    expect(await savedText()).toBe("abcdef");
  });

  it("can be cancelled while it waits for the last data", async () => {
    const t = setup();
    t.answer();
    await settle();
    t.chunk(0, 0, "abc");
    t.complete();
    await settle();
    t.queue.cancelActive();
    await settle();

    expect(t.commands()).toContain("files.transfer.cancel");
    expect(saved).toHaveLength(0);
    await vi.advanceTimersByTimeAsync(5_000); // nobody answers the cancel here
    expect(t.state()).toBe("cancelled");
  });

  it("fails when the device refuses", async () => {
    const t = setup();
    t.refuse();
    await settle();
    expect(t.state()).toBe("failed");
  });
});
