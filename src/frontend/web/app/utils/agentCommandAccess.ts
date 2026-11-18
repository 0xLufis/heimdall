/**
 * Who the agent command dialog (`ControllerCommandModal`) is for. It queues `UPDATE_CONFIG`, which the backend allows with
 * `EndpointConfigManagement`, and `FILE_CHECK`, which needs `RemoteExecution` (`AgentCommandController`); its submit button
 * checks the chosen command's own policy. So the buttons that open it need either policy: requiring `RemoteExecution`
 * locked Controls Engineers (endpoint configuration without remote execution) out of configuration updates.
 */
export function canOpenCommandDialog(access: { canManageEndpoints?: boolean | null; canExecuteRemote?: boolean | null }): boolean {
  return access.canManageEndpoints === true || access.canExecuteRemote === true
}
