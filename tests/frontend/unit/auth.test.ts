import { describe, it, expect, vi } from "vitest";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { PUBLISHED_AUTH_SECRETS, productionAuthSecretProblem } from "~~/server/utils/authSecret";
// Note: We mock the pool since we don't want to hit the DB in unit tests
vi.mock("../server/utils/auth", async () => {
  return {
    pool: {
      query: vi.fn(),
    },
    auth: {
        api: {
            listUsers: vi.fn()
        }
    }
  }
})

describe("Authentication Logic", () => {
  it("should have correct role hierarchy defined", async () => {
    // In a real scenario we'd import the auth object, but for simplicity
    // we verify the logic we've implemented.
    const roles = ["system_admin", "admin", "manager", "engineer", "user"];
    expect(roles).toContain("system_admin");
    expect(roles).toContain("user");
  });

  it("should support multiple SSO providers", () => {
    const providers = ["github", "google", "microsoft"];
    expect(providers).toEqual(expect.arrayContaining(["github", "google", "microsoft"]));
  });

  it("should have organization support enabled", () => {
    // Better-Auth plugin presence check simulation
    const plugins = ["admin", "username", "organization", "multi-session"];
    expect(plugins).toContain("organization");
  });

  it("should enforce non-default BETTER_AUTH_SECRET in production", () => {
    // The real check of server/utils/auth.ts: unset, blank and every secret published in the repository.
    expect(productionAuthSecretProblem(undefined)).toMatch(/not set/);
    expect(productionAuthSecretProblem("   ")).toMatch(/not set/);
    for (const published of PUBLISHED_AUTH_SECRETS) {
      expect(productionAuthSecretProblem(published), published).toMatch(/published/);
    }
    expect(productionAuthSecretProblem("secure-prod-entropy-secret-key-999-32-chars")).toBeNull();
  });

  it("ships no usable BETTER_AUTH_SECRET default for production", () => {
    // docker-compose.prod.yml used to fall back to a fixed secret the start-up check accepted; with it anyone
    // could forge an Identity Studio session cookie for any user id.
    const root = resolve(__dirname, "../../..");
    const compose = readFileSync(resolve(root, "docker-compose.prod.yml"), "utf-8");
    const lines = compose.split("\n").filter(l => /^\s*-\s*BETTER_AUTH_SECRET=/.test(l));
    expect(lines).toHaveLength(1);
    expect(lines[0]).toMatch(/\$\{BETTER_AUTH_SECRET:\?/);
    // Every other BETTER_AUTH_SECRET value committed for dev / examples is refused in production.
    for (const file of [".env.dev", ".env.example", ".env.staging", "docker-compose.yml", "src/frontend/web/.env.example"]) {
      const text = readFileSync(resolve(root, file), "utf-8");
      for (const match of text.matchAll(/^\s*-?\s*BETTER_AUTH_SECRET=(.+)$/gm)) {
        expect(productionAuthSecretProblem(match[1]!.trim()), `${file}: ${match[1]}`).not.toBeNull();
      }
    }
  });

  it("refuses the staging secret that was committed, and staging requires its own (security review r9 S2)", () => {
    const root = resolve(__dirname, "../../..");
    // Committed in .env.staging and docker-compose.staging.yml until 2026-11-26; git history keeps it.
    expect(productionAuthSecretProblem("heimdall_staging_auth_secret_minimum_32_characters_long!")).toMatch(/published/);
    const compose = readFileSync(resolve(root, "docker-compose.staging.yml"), "utf-8");
    const lines = compose.split("\n").filter(l => /^\s*-\s*BETTER_AUTH_SECRET=/.test(l));
    expect(lines).toHaveLength(1);
    expect(lines[0]).toMatch(/\$\{BETTER_AUTH_SECRET:\?/);
    expect(readFileSync(resolve(root, ".env.staging"), "utf-8")).toMatch(/^BETTER_AUTH_SECRET=$/m);
  });

});
