import { defineEventHandler } from 'h3'
import { listSuppliers } from '../../utils/partsCatalogueBackend'

/** The caller's suppliers (own plus shared) from the backend parts catalogue. */
export default defineEventHandler(event => listSuppliers(event))
