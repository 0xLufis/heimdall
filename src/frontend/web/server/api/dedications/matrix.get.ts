import { defineEventHandler } from 'h3'
import { backendFetch } from '../../utils/backendFetch'

/** Dedications board: machine groups x personnel groups / technicians, direct and inherited cells. */
export default defineEventHandler(event => backendFetch(event, 'delegation/dedications/matrix'))
