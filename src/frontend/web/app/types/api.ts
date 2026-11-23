export interface DashboardStats {
  totalUsers: string
  activeClients: string
  pendingAlerts: string
  avgUptime: string
}

export interface RecentClientItem {
  id: string
  hostname: string
  os: string
  lastSeen: string
}
