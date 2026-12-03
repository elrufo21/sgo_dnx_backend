using Ecommerce.Domain;

namespace Ecommerce.Application.Contracts.Companias;

public enum ActualizarConfiguracionCajaResult
{
    Actualizado,
    CompaniaNoEncontrada,
    CajasAbiertas
}

public interface ICompania
{
    Task<bool> InsertarAsync(Compania compania, CancellationToken cancellationToken = default);
    Task<bool> EditarAsync(int id, Compania compania, CancellationToken cancellationToken = default);
    Task<bool> ActualizarBoletaPorLoteAsync(int id, bool boletaPorLote, CancellationToken cancellationToken = default);
    Task<bool> ActualizarFlagCapturaAsync(int id, bool flagCaptura, CancellationToken cancellationToken = default);
    Task<bool> ActualizarListaProductosTablaAsync(int id, bool listaProductosTabla, CancellationToken cancellationToken = default);
    Task<bool> ActualizarEditarProductosObsAsync(int id, bool editarProductosObs, CancellationToken cancellationToken = default);
    Task<ActualizarConfiguracionCajaResult> ActualizarConfiguracionCajaAsync(int id, bool flagCaja, string? correosAdmin, int diasMaxDep, bool? flagAsistencia = null, CancellationToken cancellationToken = default);
    Task<bool> TieneCajasAbiertasAsync(int id, CancellationToken cancellationToken = default);
    Task<bool> EliminarAsync(int id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Compania>> ListarAsync(int page = 1, int pageSize = 50, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<EGeneral>> ListarComboAsync(int page = 1, int pageSize = 50, CancellationToken cancellationToken = default);
}
