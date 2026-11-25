"""
Report coverage of a simulated agent's SystemInfoRequest, as a current agent declares it.

A current agent lists in `SystemInfoRequest.coverage.complete_families` the inventory families its report carries in
full; the backend removes a stored inventory item the report does not name only when its family is listed. A report
without `coverage` is taken as an agent that predates it, and nothing is removed. The family rule is the agent's and
backend's `Heimdall.Contracts.Inventory.ReportedInventoryFamilies.Of`, ported here.

Pure standard library apart from the generated protobuf module passed in.
"""

HARDWARE = "Hardware"
SOFTWARE = "Software"
PHYSICAL_DRIVES = "PhysicalDrives"
DRIVERS = "Drivers"
INDUSTRIAL_OT = "IndustrialOT"
PLUGINS = "Plugins"
EXTENSIONS = "Extensions"
PLUGIN_COMPONENT_PREFIX = "plugin:"

_NOT_INVENTORY = {"Events", "Live Telemetry"}
_NAMED_FAMILIES = {HARDWARE, SOFTWARE, PHYSICAL_DRIVES, DRIVERS, INDUSTRIAL_OT}


def family_of(component_name: str):
    """The inventory family of a component (ReportedInventoryFamilies.Of); None for components that are not inventory."""
    if component_name in _NOT_INVENTORY:
        return None
    if component_name in _NAMED_FAMILIES:
        return component_name
    if component_name.startswith(PLUGIN_COMPONENT_PREFIX):
        return PLUGINS
    return EXTENSIONS


def complete_families(components) -> list:
    """
    The families a simulated report carries in full: those of its components (it always sends all of them) and
    Plugins (a simulated agent runs no plugins, so "none" is complete). Families it does not simulate (hardware,
    software, drivers, industrial OT) are not declared: the backend keeps whatever it stores for them.
    """
    families = {family_of(c.name) for c in components}
    families.discard(None)
    families.add(PLUGINS)
    return sorted(families)


def coverage(system_info_pb2, components):
    """A ReportCoverage message for `components`."""
    return system_info_pb2.ReportCoverage(complete_families=complete_families(components))
