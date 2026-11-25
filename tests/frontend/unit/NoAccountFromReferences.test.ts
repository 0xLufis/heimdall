import { beforeAll, describe, expect, it } from 'vitest'
import { openTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS } from '~~/vitest.database'
import { useDb } from '~~/server/utils/db'
import * as hbSchema from '~~/server/database/drizzle/schema'
import * as authProfiles from '~~/server/utils/authProfiles'
import { addCommentToTicket, upsertTicketInStore, resetTicketsStore, SYSTEM_TICKET_SCOPE } from '~~/server/utils/ticketsStore'

// A ticket comment or a directory sync used to insert a synthesised auth.user (`<id>@factory.corp`,
// default role) for any id it did not know (ensureBetterAuthProfile). Accounts come from sign-up,
// invitation, SSO provisioning, the seed scripts and the dev boot only.
beforeAll(openTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS)

describe('referencing a user never creates an account', () => {
  it('has no per-id provisioning helper any more', () => {
    expect('ensureBetterAuthProfile' in authProfiles).toBe(false)
    expect('resolveUserProfile' in authProfiles).toBe(false)
  })

  it('records a comment by an unknown author without creating an account for it', async () => {
    resetTicketsStore()
    upsertTicketInStore({ id: 'tkt-no-account', title: 'T', status: 'Open', comments: [], attachments: [], organizationId: null } as any)
    const comment = addCommentToTicket(SYSTEM_TICKET_SCOPE, 'tkt-no-account', { authorUserId: 'usr-ghost-commenter', authorName: 'Ghost', content: 'hi' } as any)
    expect(comment?.authorUserId).toBe('usr-ghost-commenter')
    // Give a fire-and-forget insert (the old behaviour) the chance to land.
    await new Promise(resolve => setTimeout(resolve, 50))
    const users = await useDb().select().from(hbSchema.user)
    expect(users.some(u => u.id === 'usr-ghost-commenter' || u.email === 'usr-ghost-commenter@factory.corp')).toBe(false)
  })
})
