import { stdin } from 'node:process';

const chunks: Buffer[] = [];

stdin.on('data', (chunk) => {
  chunks.push(Buffer.from(chunk));
});

stdin.on('end', () => {
  const input = Buffer.concat(chunks).toString('utf8').trim();
  console.log(`typescript-skill:${input}`);
});
