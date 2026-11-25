import { defineEventHandler } from 'h3'
import { getMfaPolicy } from '../../utils/mfaPolicyStore'

export default defineEventHandler(() => getMfaPolicy())
