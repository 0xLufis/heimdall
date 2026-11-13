using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using App.Backend.Api.Dtos;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace App.Backend.Api.Services;

public interface IGlobalSearchService
{
    Task<GlobalSearchResponse> SearchAsync(GlobalSearchQuery query, CancellationToken cancellationToken = default);
}
