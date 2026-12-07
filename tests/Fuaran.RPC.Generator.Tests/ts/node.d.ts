// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Diametrical Ltd

// The two Node modules the corpus harness reads with, declared as far as it uses them: the check compiles with no
// type package installed but the compiler itself.

declare module "node:fs" {
  export function readFileSync(path: string): Uint8Array;
}

declare module "node:crypto" {
  export function createHash(algorithm: "sha256"): { update(data: Uint8Array): { digest(encoding: "hex"): string } };
}
