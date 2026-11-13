/** A directory group (Entra ID / AD) mapped to a Heimdall role (backend SecurityGroupMapping). */
export interface SecurityGroupMapping {
  id: string
  identityProvider: string
  groupIdentifier: string
  displayName: string
  mappedRole: string
  organizationId?: string | null
  isEnabled: boolean
  createdAt: string
  updatedAt: string
  sourceTicketId?: string | null
  sourceSystem?: string | null
  requestedBy?: string | null
  approvedBy?: string | null
  reason?: string | null
}

/** An outside-IT automation API key as listed (never the secret). */
export interface SafeAutomationApiKey {
  id: string
  name: string
  keyPrefix: string
  scopes: string[]
  systemType: 'Jira' | 'ServiceNow' | 'Ansible' | 'PowerAutomate' | 'Custom'
  /** Organisation the key acts for; null for a platform key over every organisation. */
  organizationId?: string | null
  revokedAt?: string | null
  createdBy: string
  createdAt: string
  expiresAt: string | null
  lastUsedAt: string | null
  isActive: boolean
  description?: string
}
