import { Engine } from './engine.js';
registerProcessor('hum', class extends AudioWorkletProcessor {
  constructor() {
    super(); this.e = new Engine(sampleRate, m => this.port.postMessage(m));
    this.port.onmessage = ({ data: m }) => m.type === 'start' ? this.e.start(m.cfg) : m.type === 'stop' ? this.e.stop() : m.type === 'active' ? this.e.setActive(m.on) : 0;
  }
  process(inp, out) {
    const x = inp[0]?.[0], o = out[0];
    for (let i = 0; i < o[0].length; i++) { const y = this.e.tick(x ? x[i] : 0); for (const c of o) c[i] = y; }
    return true;
  }
});
