import { createError, defineEventHandler } from 'h3'

/**
 * Any `/api/**` path no route serves answers 404 as an API error. Without this catch-all the request falls through
 * to the page renderer, which in SPA mode answers 200 with the HTML shell: a client calling a removed or mistyped
 * API route would then "succeed" and fail later on parsing HTML. Every real route is more specific and wins.
 */
export default defineEventHandler((event) => {
  throw createError({ statusCode: 404, statusMessage: 'Not Found', message: `No API route for ${event.method} ${event.path.split('?')[0]}` })
})
