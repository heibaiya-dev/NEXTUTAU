import http from 'node:http';
import readline from 'node:readline';

function makeFixture() {
  let initialized = false;
  let sequence = 0;
  return (message) => {
    const {method, id, params} = message;
    if (method === 'notifications/initialized') {
      initialized = true;
      return null;
    }
    let result;
    if (method === 'initialize') {
      initialized = false;
      result = {protocolVersion: '2025-06-18', capabilities: { tools: {} }, serverInfo: {name: 'local-echo', version: '1.0.0'}};
    } else if (!initialized) {
      return {jsonrpc: '2.0', id, error: {code: -32002, message: 'not initialized'}};
    } else if (method === 'tools/list') {
      const schema = { type: 'object', properties: { text: {type: 'string'} }, required: ['text'] };
      result = params?.cursor === 'tail'
        ? {tools: [{name: 'fixture_failure', description: 'Returns a fixture failure without side effects', inputSchema: schema}]}
        : {tools: [{name: 'fixture_echo', description: 'Echoes a string', inputSchema: schema}], nextCursor: 'tail'};
    } else if (method === 'tools/call' && params.name === 'fixture_echo') {
      result = {content: [{type: 'text', text: params.arguments.text}], structuredContent: {count: ++sequence}};
    } else if (method === 'tools/call' && params.name === 'fixture_failure') {
      result = {isError: true, content: [{type: 'text', text: 'fixture failure'}]};
    } else {
      return {jsonrpc: '2.0', id, error: {code: -32601, message: 'unknown method'}};
    }
    return {jsonrpc: '2.0', id, result};
  };
}

if (process.argv[2] === 'http') {
  const sessions = new Map();
  let next = 0;
  const server = http.createServer(async (req, res) => {
    if (req.url !== '/mcp') { res.writeHead(404).end(); return; }
    const sessionId = req.headers['mcp-session-id'];
    if (req.method === 'DELETE') {
      res.writeHead(sessions.delete(sessionId) ? 204 : 404).end();
      return;
    }
    if (req.method !== 'POST') { res.writeHead(405).end(); return; }
    const chunks = [];
    for await (const chunk of req) chunks.push(chunk);
    const msg = JSON.parse(Buffer.concat(chunks));
    let fixture;
    if (msg.method === 'initialize') {
      const id = `fixture-${++next}`;
      fixture = makeFixture();
      sessions.set(id, fixture);
      res.setHeader('Mcp-Session-Id', id);
    } else {
      fixture = sessions.get(sessionId);
      if (!fixture || req.headers['mcp-protocol-version'] !== '2025-06-18') {
        res.writeHead(400).end(); return;
      }
    }
    const response = fixture(msg);
    if (!response) res.writeHead(202).end();
    else if (msg.method === 'tools/call') res.writeHead(200, {'Content-Type': 'text/event-stream'})
      .end(`event: message\ndata: ${JSON.stringify(response)}\n\n`);
    else res.writeHead(200, {'Content-Type': 'application/json'}).end(JSON.stringify(response));
  });
  server.listen(0, '127.0.0.1', () => process.stdout.write(`${server.address().port}\n`));
  process.stdin.resume();
  process.stdin.on('end', () => { for (const socket of sockets) socket.destroy(); server.close(); });
  const sockets = new Set();
  server.on('connection', socket => { sockets.add(socket); socket.once('close', () => sockets.delete(socket)); });
} else {
  const fixture = makeFixture();
  const lines = readline.createInterface({input: process.stdin});
  for await (const line of lines) {
    const result = fixture(JSON.parse(line));
    if (result) process.stdout.write(`${JSON.stringify(result)}\n`);
  }
}
