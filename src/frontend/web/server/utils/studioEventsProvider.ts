import { eq, and, gt, lt, gte, desc, asc, count } from "drizzle-orm";
import { useDb } from "./db";
import { authEvents } from "../database/drizzle/schema";
import type { AuthEvent as StudioAuthEvent, AuthEventType as StudioAuthEventType, EventIngestionProvider } from "better-auth-studio";

/**
 * A stored identity audit event (`auth.auth_events`). `type` is Better-Auth Studio's event type or
 * one of Heimdall's own (`mfa.*`); Studio sees the latter through {@link studioEventsProviderFor}.
 */
export interface AuthEvent {
  id: string;
  type: string;
  timestamp: Date;
  status: "success" | "failed";
  userId?: string;
  sessionId?: string;
  organizationId?: string;
  metadata?: Record<string, any>;
  ipAddress?: string;
  userAgent?: string;
  source: "app" | "api";
  display?: {
    message: string;
    severity?: "info" | "success" | "warning" | "failed";
  };
}

export interface EventQueryOptions {
  limit?: number;
  offset?: number;
  after?: string;
  sort?: "asc" | "desc";
  type?: string;
  userId?: string;
  since?: Date;
}

export interface EventQueryResult {
  events: AuthEvent[];
  hasMore: boolean;
  nextCursor: string | null;
}

export const createDrizzleEventsProvider = () => {
  const db = useDb();

  return {
    async ingest(event: AuthEvent): Promise<void> {
      try {
        await db.insert(authEvents).values({
          id: event.id || crypto.randomUUID(),
          type: event.type,
          timestamp: event.timestamp || new Date(),
          status: event.status || "success",
          userId: event.userId ?? null,
          sessionId: event.sessionId ?? null,
          organizationId: event.organizationId ?? null,
          metadata: event.metadata ? JSON.stringify(event.metadata) : null,
          ipAddress: event.ipAddress ?? null,
          userAgent: event.userAgent ?? null,
          source: event.source || "app",
          displayMessage: event.display?.message || event.type,
          displaySeverity: event.display?.severity || "info",
        });
      } catch (err) {
        console.error("[DrizzleEventsProvider] Ingest error:", err);
      }
    },

    async ingestBatch(events: AuthEvent[]): Promise<void> {
      for (const event of events) {
        await this.ingest(event);
      }
    },

    async query(options: EventQueryOptions = {}): Promise<EventQueryResult> {
      try {
        const limit = options.limit || 50;
        const conditions: any[] = [];

        if (options.userId) {
          conditions.push(eq(authEvents.userId, options.userId));
        }
        if (options.type) {
          conditions.push(eq(authEvents.type, options.type));
        }
        if (options.since) {
          conditions.push(gte(authEvents.timestamp, options.since));
        }
        if (options.after) {
          if (options.sort === "asc") {
            conditions.push(gt(authEvents.id, options.after));
          } else {
            conditions.push(lt(authEvents.id, options.after));
          }
        }

        const whereClause = conditions.length > 0 ? and(...conditions) : undefined;
        const orderBy = options.sort === "asc"
          ? [asc(authEvents.timestamp), asc(authEvents.id)]
          : [desc(authEvents.timestamp), desc(authEvents.id)];

        let query = db.select().from(authEvents);
        if (whereClause) {
          query = query.where(whereClause) as any;
        }
        query = query.orderBy(...orderBy).limit(limit + 1) as any;
        if (options.offset) {
          query = query.offset(options.offset) as any;
        }

        const rows = await query;
        const hasMore = rows.length > limit;
        const items = rows.slice(0, limit);

        const events: AuthEvent[] = items.map((row) => ({
          id: row.id,
          type: row.type,
          timestamp: new Date(row.timestamp),
          status: (row.status as any) || "success",
          userId: row.userId || undefined,
          sessionId: row.sessionId || undefined,
          organizationId: row.organizationId || undefined,
          metadata: row.metadata ? JSON.parse(row.metadata) : {},
          ipAddress: row.ipAddress || undefined,
          userAgent: row.userAgent || undefined,
          source: (row.source as any) || "app",
          display: {
            message: row.displayMessage || row.type,
            severity: (row.displaySeverity as any) || "info",
          },
        }));

        return {
          events,
          hasMore,
          nextCursor: hasMore && events.length > 0 ? events[events.length - 1]?.id ?? null : null,
        };
      } catch (err) {
        console.error("[DrizzleEventsProvider] Query error:", err);
        return { events: [], hasMore: false, nextCursor: null };
      }
    },

    async count(): Promise<number> {
      try {
        const res = await db.select({ val: count() }).from(authEvents);
        return Number(res[0]?.val ?? 0);
      } catch {
        return 0;
      }
    },

    async healthCheck(): Promise<boolean> {
      return true;
    },
  };
};

// ─── Better-Auth Studio adapter ──────────────────────────────────────────────

/**
 * Event types Better-Auth Studio knows (`AuthEventType` of better-auth-studio). A `Record` so the
 * compiler flags a Studio upgrade that adds or drops a type.
 */
const STUDIO_EVENT_TYPES: Record<StudioAuthEventType, true> = {
  'user.joined': true, 'user.logged_in': true, 'user.updated': true, 'user.logged_out': true,
  'user.password_changed': true, 'user.email_verified': true, 'user.banned': true, 'user.unbanned': true,
  'user.deleted': true, 'user.delete_verification_requested': true,
  'organization.created': true, 'organization.deleted': true, 'organization.updated': true,
  'member.added': true, 'member.removed': true, 'member.role_changed': true,
  'session.created': true, 'login.failed': true,
  'password.reset_requested': true, 'password.reset_completed': true,
  'password.reset_requested_otp': true, 'password.reset_completed_otp': true,
  'oauth.linked': true, 'oauth.unlinked': true, 'oauth.sign_in': true,
  'team.created': true, 'team.updated': true, 'team.deleted': true, 'team.member.added': true, 'team.member.removed': true,
  'invitation.created': true, 'invitation.accepted': true, 'invitation.rejected': true, 'invitation.cancelled': true,
  'phone_number.otp_requested': true, 'phone_number.verification': true
}

/** Heimdall's own audit types shown in Studio as the closest Studio type (the message and the original type are kept). */
const HEIMDALL_TO_STUDIO_TYPE: Record<string, StudioAuthEventType> = {
  'mfa.enabled': 'user.updated',
  'mfa.disabled': 'user.updated',
  'mfa.backup_codes_regenerated': 'user.updated',
  'mfa.backup_code_used': 'user.logged_in'
}

/**
 * One stored event as Studio shows it: Studio types unchanged, Heimdall MFA types mapped (with
 * `metadata.heimdallEventType` and the original display message), anything else left out. The
 * stored row is never changed, so Heimdall's own audit keeps every type.
 */
export function toStudioEvent(event: AuthEvent): StudioAuthEvent | null {
  if (event.type in STUDIO_EVENT_TYPES) return event as StudioAuthEvent
  const mapped = HEIMDALL_TO_STUDIO_TYPE[event.type]
  if (!mapped) return null
  return {
    ...event,
    type: mapped,
    metadata: { ...(event.metadata ?? {}), heimdallEventType: event.type },
    display: { message: event.display?.message || event.type, severity: event.display?.severity ?? 'info' }
  }
}

/** The Heimdall events provider in the shape Better-Auth Studio expects (`StudioConfig.events.provider`). */
export function studioEventsProviderFor(base: ReturnType<typeof createDrizzleEventsProvider>): EventIngestionProvider {
  return {
    ingest: event => base.ingest(event),
    ingestBatch: events => base.ingestBatch(events),
    async query(options) {
      const result = await base.query(options)
      return { ...result, events: result.events.map(toStudioEvent).filter((e): e is StudioAuthEvent => e !== null) }
    },
    count: () => base.count(),
    healthCheck: () => base.healthCheck()
  }
}
