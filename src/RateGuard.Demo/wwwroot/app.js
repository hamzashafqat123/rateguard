"use strict";

const CLIENTS = [
  { id: "acme", name: "Acme", route: "search", quota: "search", every: 1000, size: 1,
    about: "Polite: one search a second, under its quota." },
  { id: "globex", name: "Globex", route: "search", quota: "search", every: 700, size: 8,
    about: "Greedy: eight searches at a time, split across both servers." },
  { id: "initech", name: "Initech", route: "payments", quota: "payments", every: 1500, size: 2,
    about: "Calls payments, a route that refuses traffic when the store is down." },
];

const $ = (selector, root = document) => root.querySelector(selector);
let run = 0; // Goes up when the store restarts, so answers from before are not counted.


class ClientCard {
  constructor(client, limit, instances) {
    this.client = client;
    this.limit = limit;
    this.root = $("#client-template").content.firstElementChild.cloneNode(true);
    this.field = name => $(`[data-${name}]`, this.root);
    this.field("name").textContent = client.name;
    this.field("about").textContent = client.about;
    this.field("capacity").textContent = `/ ${limit.capacity} tokens`;
    this.field("refill").textContent = `Refills ${limit.refillPerSecond} per second`;
    this.field("burst").addEventListener("click", () => this.send(40));
    instances.forEach(instance => this.lane(instance.name));
    $("#clients").append(this.root);
    this.level = limit.capacity;
    this.levelAt = performance.now();
    this.levelKnown = true;
    this.resetCounts();
    this.queue = Promise.resolve();
  }

  resetCounts() {
    this.allowed = this.refused = 0;
    this.countingSince = null;
  }

  tick() {
    if (this.field("auto").checked && !this.busy && !document.hidden) this.send(this.client.size);
  }

  /** One batch at a time per client, so the counts always cover complete batches. */
  send(requests) {
    this.busy = true;
    const mine = this.queue = this.queue.then(() => this.sendNow(requests)).catch(showProblem).finally(() => {
      if (this.queue === mine) this.busy = false;
    });
  }

  async sendNow(requests) {
    const startedIn = run;
    const started = performance.now();
    const response = await fetch("/demo/burst", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ client: this.client.id, route: this.client.route, requests }),
    });
    if (!response.ok) throw new Error(`The demo server answered ${response.status}.`);
    const calls = await response.json();
    this.showCalls(calls);
    if (startedIn !== run) return;

    if (calls.some(call => call.decidedBy !== "Shared")) {
      this.resetCounts();
    } else {
      this.countingSince ??= started;
      this.allowed += calls.filter(call => call.status === 200).length;
      this.refused += calls.filter(call => call.status !== 200).length;
    }
  }

  showCalls(calls) {
    for (const call of calls) {
      const dots = this.lane(call.instance);
      const dot = document.createElement("i");
      if (call.status !== 200) dot.className = "no";
      dots.append(dot);
      while (dots.childElementCount > 28) dots.firstElementChild.remove();
    }

    const by = calls.at(-1).decidedBy;
    this.field("decider").textContent = {
      Shared: "Decided by shared store",
      Local: "Decided by each server",
      Unavailable: "Refused with 503",
    }[by] ?? "A server did not answer";

    // The answer that left the least is the newest one. Without the store, each server has its own bucket: add them up.
    const lowest = new Map();
    for (const { instance, remaining } of calls) {
      if (remaining === null) continue;
      const bucket = by === "Shared" ? "shared" : instance;
      lowest.set(bucket, Math.min(lowest.get(bucket) ?? Infinity, remaining));
    }
    this.levelKnown = by !== "Unavailable";
    if (lowest.size > 0) {
      this.level = [...lowest.values()].reduce((a, b) => a + b);
      this.levelAt = performance.now();
    }
  }

  lane(instance) {
    let lane = $(`[data-lane="${instance}"]`, this.root);
    if (!lane) {
      lane = document.createElement("div");
      lane.className = "lane";
      lane.dataset.lane = instance;
      lane.innerHTML = "<b></b><div class='dots'></div>";
      $("b", lane).textContent = instance;
      this.field("lanes").append(lane);
    }
    return $(".dots", lane);
  }

  /** Between answers the page works out the refill itself, as any client could from the response headers. */
  draw(now) {
    const { capacity, refillPerSecond } = this.limit;
    const level = !this.levelKnown ? 0 : Math.min(capacity, this.level + (now - this.levelAt) / 1000 * refillPerSecond);
    this.field("water").style.transform = `scaleY(${level / capacity})`;
    this.field("level").textContent = this.levelKnown ? Math.floor(level) : "–";
    this.field("allowed").textContent = this.allowed;
    this.field("refused").textContent = this.refused;
    this.field("ceiling").textContent = this.countingSince === null
      ? "–"
      : capacity + Math.floor((now - this.countingSince) / 1000 * refillPerSecond);
  }
}

function showProblem(error) {
  $("#notice").textContent = error.message;
}

function showState(state) {
  $("#instances").replaceChildren(...state.instances.map(instance => {
    const line = document.createElement("p");
    const name = document.createElement("strong");
    const breaker = document.createElement("span");
    name.textContent = `Server ${instance.name}`;
    breaker.textContent = instance.breaker === "Unreachable" ? "unreachable" : `breaker ${instance.breaker.toLowerCase()}`;
    breaker.classList.toggle("bad", instance.breaker !== "Closed");
    line.append(name, " ", breaker);
    return line;
  }));

  const up = state.instances.some(instance => instance.redisConnected);
  const status = $("#store-status");
  status.textContent = up ? "running" : "down";
  status.classList.toggle("bad", !up);
  const toggle = $("#store-toggle");
  toggle.hidden = !state.canStopRedis;
  toggle.disabled = false;
  toggle.textContent = up ? "Stop the store" : "Start the store";
  toggle.dataset.action = up ? "stop" : "start";
  $("#notice").textContent = up
    ? ""
    : "The store is really stopped. Search falls back to half a quota on each server; payments answers 503.";
}

async function refresh() {
  try {
    const state = await (await fetch("/demo/state")).json();
    showState(state);
    return state;
  } catch {
    showProblem(new Error("The demo server is not answering."));
  }
}

$("#store-toggle").addEventListener("click", async event => {
  event.target.disabled = true;
  run++;
  await fetch(`/demo/redis/${event.target.dataset.action}`, { method: "POST" }).catch(showProblem);
  run++;
  cards.forEach(card => card.resetCounts());
  await refresh();
});

const cards = [];
(async () => {
  const state = await refresh();
  if (!state) return;
  for (const client of CLIENTS) {
    const card = new ClientCard(client, state.limits[client.quota], state.instances);
    cards.push(card);
    card.tick();
    setInterval(() => card.tick(), client.every);
  }
  cards[1].send(40); // Something to see straight away.
  setInterval(refresh, 1500);
  const frame = now => {
    cards.forEach(card => card.draw(now));
    requestAnimationFrame(frame);
  };
  requestAnimationFrame(frame);
})();
