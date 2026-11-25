using Heimdall.Contracts.Enums;

namespace Heimdall.Backend.Api.Dtos;

// Request / response types of DelegationController (moved out of the controller file; JSON shapes unchanged).

public record BindRecipeRequest(Guid MachineId, Guid RecipeId, DelegationDiscipline Discipline = DelegationDiscipline.General);
