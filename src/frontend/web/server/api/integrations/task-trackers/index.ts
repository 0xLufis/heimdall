import { defineEventHandler } from 'h3'
import { forwardTaskTracking, TRACKER_CONNECTION_ROUTES } from '../../../utils/taskTrackingProxy'

/** `GET|POST /api/integrations/task-trackers`: tracker connections (secrets are never returned). */
export default defineEventHandler(event =>
  forwardTaskTracking(event, TRACKER_CONNECTION_ROUTES, 'v1/integrations/task-trackers', '', 'TaskTrackerProxy'))
