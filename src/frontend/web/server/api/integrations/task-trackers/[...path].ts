import { defineEventHandler } from 'h3'
import { forwardTaskTracking, routePath, TRACKER_CONNECTION_ROUTES } from '../../../utils/taskTrackingProxy'

/** Tracker connections: `GET|PUT|DELETE {id}`, `POST {id}/test`, `POST {id}/webhook-secret`. */
export default defineEventHandler(event =>
  forwardTaskTracking(event, TRACKER_CONNECTION_ROUTES, 'v1/integrations/task-trackers', routePath(event.context.params?.path), 'TaskTrackerProxy'))
