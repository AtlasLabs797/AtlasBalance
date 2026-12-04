namespace AtlasBalance.API.DTOs;

/// <summary>
/// Construccion unica de la respuesta paginada del contrato de la API
/// ({ data, total, page, page_size, total_pages }).
/// </summary>
public static class PaginatedResponseFactory
{
    /// <summary>
    /// Con total == 0 devuelve 0 paginas (Ceiling(0 / pageSize) == 0).
    /// </summary>
    public static int CalculateTotalPages(int total, int pageSize)
    {
        return (int)Math.Ceiling(total / (double)pageSize);
    }

    public static PaginatedResponse<T> Create<T>(IReadOnlyList<T> data, int total, int page, int pageSize)
    {
        return new PaginatedResponse<T>
        {
            Data = data,
            Total = total,
            Page = page,
            PageSize = pageSize,
            TotalPages = CalculateTotalPages(total, pageSize)
        };
    }
}
