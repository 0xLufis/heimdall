import { defineEventHandler } from 'h3'
import { forwardTaskTracking, routePath, TASK_BOARD_ROUTES } from '../../utils/taskTrackingProxy'

/**
 * Native task board: `GET|PUT|DELETE {id}`, `POST {id}/move`, `GET overview`, `GET mention-targets`,
 * `POST {id}/blockers`, `DELETE {id}/blockers/{blockerId}`, `GET|POST {id}/comments`,
 * `PUT|DELETE {id}/comments/{commentId}` (see `TASK_BOARD_ROUTES`).
 */
export default defineEventHandler(event =>
  forwardTaskTracking(event, TASK_BOARD_ROUTES, 'v1/tasks', routePath(event.context.params?.path), 'TaskBoardProxy'))
