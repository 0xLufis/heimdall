import { defineEventHandler, setHeader } from 'h3'
import { exportTwinCatDut, ticketTemplateCatalogFor } from '../../../utils/ticketTemplatesStore'
import { organizationKeyFor } from '../../../utils/organizationPartitions'

export default defineEventHandler(async (event) => {
  // The caller's organisation's catalogue, never another tenant's.
  const catalog = ticketTemplateCatalogFor(await organizationKeyFor(event))
  const templates = catalog.list()
  const dutXml = exportTwinCatDut(templates)

  setHeader(event, 'Content-Type', 'application/xml; charset=utf-8')
  setHeader(event, 'Content-Disposition', 'attachment; filename="E_HeimdallErrorCode.TcDUT"')

  return dutXml
})
