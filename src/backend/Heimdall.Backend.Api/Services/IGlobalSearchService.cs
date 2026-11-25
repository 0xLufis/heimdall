using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services;

public interface IGlobalSearchService
{
    Task<GlobalSearchResponse> SearchAsync(GlobalSearchQuery query, CancellationToken cancellationToken = default);
}
