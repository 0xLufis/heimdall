import { createError, defineEventHandler, parseCookies, readBody, getRequestHeaders, type H3Event } from "h3";
import { betterAuthStudio } from "better-auth-studio/nuxt";
import studioConfig from "../../studio.config";
import { authorizeStudioRequest, STUDIO_COOKIE_NAME } from "./studioWriteGuard";

const STUDIO_BASE_PATH = studioConfig.basePath || "/admin/studio";

/** The secret better-auth-studio encrypts its session cookie with (its getSessionSecret order). */
function studioSessionSecret(): string {
  return (studioConfig.access as { secret?: string } | undefined)?.secret
    || (studioConfig.auth as any)?.options?.secret
    || process.env.BETTER_AUTH_SECRET
    || "studio-default-secret";
}

/** Request path relative to the Studio mount, without the query string. */
function studioRelativePath(event: H3Event): string {
  const path = (event.path || "/").split("?")[0] || "/";
  return path.startsWith(STUDIO_BASE_PATH) ? path.slice(STUDIO_BASE_PATH.length) || "/" : path;
}

const underlyingHandler = betterAuthStudio(studioConfig);

export const handleStudioEvent = async (event: H3Event) => {
  // Ensure globalThis.readBody is available as expected by better-auth-studio nuxt adapter
  if (typeof (globalThis as any).readBody !== "function") {
    (globalThis as any).readBody = readBody;
  }

  // better-auth-studio's nuxt adapter runs Object.entries(event.headers).
  // Because H3Event.headers is a Web Headers instance whose properties are not own-enumerable,
  // Object.entries returns []. We override event.headers with a plain record so Object.entries works.
  const plainHeaders = getRequestHeaders(event);
  // Read before the headers are replaced below.
  const studioCookie = event.node?.req?.headers ? parseCookies(event)[STUDIO_COOKIE_NAME] : undefined;
  try {
    Object.defineProperty(event, "headers", {
      value: plainHeaders,
      configurable: true,
      writable: true,
      enumerable: true,
    });
  } catch {
    (event as any).headers = plainHeaders;
  }

  // Pre-parse body for mutation methods so convertNuxtToUniversal can read it
  if (["POST", "PUT", "PATCH", "DELETE"].includes(event.method)) {
    if ((event as any).body === undefined) {
      try {
        (event as any).body = await readBody(event);
      } catch {
        // Ignored if body is empty or not JSON
      }
    }
  }

  // Studio writes users and roles straight to the database: apply the admin-endpoint rules first
  // (studioWriteGuard.ts).
  const decision = await authorizeStudioRequest({
    method: event.method,
    path: studioRelativePath(event),
    body: (event as any).body,
    sessionCookie: studioCookie,
    secret: studioSessionSecret(),
  });
  if (decision.status !== 200) {
    throw createError({ statusCode: decision.status, statusMessage: decision.reason });
  }

  return underlyingHandler(event);
};

export const createStudioRouteHandler = () => defineEventHandler(handleStudioEvent);
