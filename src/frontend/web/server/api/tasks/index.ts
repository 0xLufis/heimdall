import { defineEventHandler } from 'h3'
import { forwardTaskTracking, TASK_BOARD_ROUTES } from '../../utils/taskTrackingProxy'

/** `GET|POST /api/tasks`: native task board tasks of the caller's organisation / create one. */
export default defineEventHandler(event => forwardTaskTracking(event, TASK_BOARD_ROUTES, 'v1/tasks', '', 'TaskBoardProxy'))
