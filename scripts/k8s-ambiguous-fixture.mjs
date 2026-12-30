// Local fixture for verifying an ambiguous privileged-action outcome against the disposable
// kind demo. It is NOT part of the application stack. It accepts the read-only deployment list
// and scale calls from the app, applies a scale request to the demo workload through the
// operator's kubectl identity, then deliberately drops the scale response so the app must
// classify the result as unknown and reconcile with a read-only deployment read.
//
// Safety: only the exact disposable target knowledge-agent-demo/payments-api is accepted, only
// replicas 1..4 are allowed, and kubectl always targets the explicit demo kind context.
import http from 'node:http';
import { execFileSync } from 'node:child_process';

const port = Number(process.env.AMBIGUOUS_FIXTURE_PORT || 16444);
const context = 'kind-knowledge-agent-k8s-demo';
const namespace = 'knowledge-agent-demo';
const deployment = 'payments-api';
const maxReplicas = 4;
const listPath = `/apis/apps/v1/namespaces/${namespace}/deployments`;
const singlePath = `${listPath}/${deployment}`;
const scalePath = `${singlePath}/scale`;

let patchCount = 0;
let scaleCallCount = 0;
const scaleCalls = [];
const pendingSockets = new Set();

function kubectl(args) {
  return execFileSync('kubectl', ['--context', context, '--namespace', namespace, ...args], {
    encoding: 'utf8',
    timeout: 20000,
    stdio: ['ignore', 'pipe', 'pipe']
  });
}

function deploymentJson() {
  // Shows the same deployment object the real Kubernetes API would return for this workload.
  return JSON.parse(kubectl(['get', 'deployment', deployment, '-o', 'json']));
}

function sendJson(res, status, body) {
  const payload = JSON.stringify(body);
  res.writeHead(status, {
    'Content-Type': 'application/json',
    'Content-Length': Buffer.byteLength(payload),
    'Cache-Control': 'no-store'
  });
  res.end(payload);
}

function readBody(req) {
  return new Promise((resolve, reject) => {
    let body = '';
    req.on('data', chunk => {
      body += chunk;
      if (body.length > 64 * 1024) reject(new Error('body too large'));
    });
    req.on('end', () => resolve(body));
    req.on('error', reject);
  });
}

const server = http.createServer(async (req, res) => {
  const path = new URL(req.url, `http://127.0.0.1:${port}`).pathname.replace(/\/+$/, '') || '/';

  try {
    if (req.method === 'GET' && path === '/fixture/status') {
      return sendJson(res, 200, {
        target: `${namespace}/${deployment}`,
        patchCount,
        scaleCallCount,
        scaleCalls
      });
    }

    if (req.method === 'GET' && path === listPath) {
      return sendJson(res, 200, {
        apiVersion: 'apps/v1',
        kind: 'DeploymentList',
        items: [deploymentJson()]
      });
    }

    if (req.method === 'GET' && (path === singlePath || path === scalePath)) {
      return sendJson(res, 200, deploymentJson());
    }

    if (req.method === 'PATCH' && path === scalePath) {
      patchCount++;
      const raw = await readBody(req);
      let replicas;
      try {
        replicas = Number(JSON.parse(raw)?.spec?.replicas);
      } catch {
        return sendJson(res, 400, { kind: 'Status', status: 'Failure', message: 'invalid scale body' });
      }
      if (!Number.isInteger(replicas) || replicas < 1 || replicas > maxReplicas) {
        return sendJson(res, 422, {
          kind: 'Status', status: 'Failure',
          message: `fixture allows replicas 1..${maxReplicas} for ${namespace}/${deployment} only`
        });
      }

      // Apply the requested change through the operator kubectl, then deliberately leave the
      // HTTP response unanswered. The app's configured Kubernetes timeout expires and must not
      // send the write again; its read-only reconciliation request arrives on a new connection.
      kubectl(['scale', `deployment/${deployment}`, `--replicas=${replicas}`]);
      scaleCallCount++;
      scaleCalls.push({ replicas, at: new Date().toISOString() });
      console.log(`[ambiguous-fixture] applied scale to ${replicas} replicas; dropping response (call ${scaleCallCount})`);

      pendingSockets.add(req.socket);
      const drop = setTimeout(() => {
        pendingSockets.delete(req.socket);
        req.socket.destroy();
      }, 20000);
      const cleanup = () => {
        clearTimeout(drop);
        pendingSockets.delete(req.socket);
      };
      res.on('close', cleanup);
      req.on('close', cleanup);
      // Intentionally no res.end(): the client sees a timeout after the side effect was applied.
      return;
    }

    sendJson(res, 404, {
      kind: 'Status', status: 'Failure',
      message: `fixture only serves ${namespace}/${deployment} read and scale paths`
    });
  } catch (error) {
    console.error(`[ambiguous-fixture] request failed: ${error.message}`);
    if (!res.headersSent) {
      sendJson(res, 503, { kind: 'Status', status: 'Failure', message: 'fixture kubectl failed' });
    } else {
      res.destroy();
    }
  }
});

server.on('connection', socket => {
  socket.on('close', () => pendingSockets.delete(socket));
});

function shutdown() {
  for (const socket of pendingSockets) socket.destroy();
  server.close(() => process.exit(0));
  setTimeout(() => process.exit(0), 1000).unref();
}
process.on('SIGINT', shutdown);
process.on('SIGTERM', shutdown);

server.listen(port, '127.0.0.1', () => {
  console.log(`[ambiguous-fixture] listening on http://127.0.0.1:${port} for ${namespace}/${deployment} (context ${context})`);
});
