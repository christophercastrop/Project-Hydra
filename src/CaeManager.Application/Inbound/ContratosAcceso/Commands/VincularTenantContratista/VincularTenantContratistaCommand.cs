using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CotejarCifEmpresaContratista;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;

/// <summary>
/// El Gestor CAE del Tenant TCE vincula su contrato de acceso con el Tenant TEC de la Empresa contratista: su mitad del apretón
/// de dos actos de Inbound M1 (la otra es la <c>AutorizacionLecturaDocumental</c> que concede el Tenant TEC). Una sola vez:
/// ver <see cref="ContratoAcceso.VincularTenantContratista"/>.
///
/// <para>
/// <b>El Tenant TEC sale del CIF de la Empresa contratista del propio contrato (DN-1 (b), decisión de Chris del 2026-12-05).</b>
/// El CIF confirmado en pantalla es una condición del vínculo: editar la Empresa no renueva la Version del contrato.
/// El identificador del Tenant TEC lo resuelve y lo escribe la función
/// <c>app_inbound_vincular_contrato_por_cif</c> (<see cref="IVinculoContratoPorCif"/>), y la aplicación solo sabe si quedó
/// vinculado. Si el CIF no es de ningún Tenant TEC que participe, la respuesta es «sin coincidencia», sin más detalle. El
/// atajo de copiar el vínculo de otro contrato del mismo Tenant TCE es <see cref="VincularComoEnContratoCommand"/>. Vincular
/// solo no da lectura: la dan las funciones <c>app_inbound_*</c>, y solo con la autorización expresa y vigente del Tenant TEC
/// y con la línea Inbound vigente en el Producto Contratado del Tenant TCE (DN-7).
/// </para>
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record VincularTenantContratistaCommand(Guid ContratoAccesoId, Guid Version, string CifConfirmado) : ICommand, IComandoInbound;

public class VincularTenantContratistaCommandValidator : AbstractValidator<VincularTenantContratistaCommand>
{
    public VincularTenantContratistaCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.CifConfirmado).NotEmpty();
    }
}

/// <summary>Errores del vínculo con el Tenant TEC, compartidos por el vínculo por CIF y el atajo.</summary>
public static class VinculoTenantContratistaErrores
{
    public static readonly Error NoEncontrado = Error.Crear("ContratoAcceso.NoEncontrado", "El contrato de acceso no existe o no tienes acceso.");

    public static readonly Error YaVinculado = Error.Crear(
        "ContratoAcceso.TenantContratistaYaVinculado",
        "Este contrato ya está vinculado con la organización de la Empresa contratista: para corregirlo, cierra el contrato y crea otro.");

    /// <summary>El de <see cref="ConcurrenciaOptimista"/>, para cuando el cambio lo detecta la función con el contrato bloqueado.</summary>
    public static readonly Error Conflicto = Error.Crear(
        ConcurrenciaOptimista.CodigoConflicto,
        "Otra persona modificó este contrato de acceso mientras lo editabas. Vuelve a abrirlo para ver los cambios y aplica los tuyos de nuevo.");

    /// <summary>
    /// R3-02: un contrato cerrado no se vincula por CIF (decisión de Chris del 2026-12-10) ni con el atajo (extensión de la
    /// coordinación del 2026-12-11, por la misma causa). El mismo código y texto que <c>CerrarContratoAccesoCommand</c> da al contrato ya cerrado.
    /// </summary>
    public static readonly Error ContratoCerrado = Error.Crear("ContratoAcceso.YaCerrado", "Este contrato de acceso ya está cerrado.");

    public static readonly Error CifModificado = Error.Crear(
        "ContratoAcceso.CifModificado",
        "El CIF de la Empresa contratista ha cambiado. Revisa el nuevo CIF y vuelve a confirmar el vínculo.");

    public static readonly Error SinCoincidencia = Error.Crear(
        "ContratoAcceso.SinCoincidenciaCif",
        "No hay ninguna organización en TALVEG con el CIF de la Empresa contratista de este contrato.");
}

/// <summary>
/// Autoridad, en este orden y antes de llamar a la función: la capacidad <see cref="CapacidadInbound.GestionarInbound"/>; el
/// lado de gestión (un usuario de portal se rechaza igual que sin capacidad) y el ámbito efectivo sobre el Cliente empresarial
/// del contrato (<see cref="ContratoAccesoAutorizacion.VisibleAsync"/>). Un contrato no visible da el mismo error que uno
/// inexistente. Con papel Inbound en una petición Inbound (Q25), la cartera Inbound solo fija la cola por defecto. La
/// autoridad de Tenant (el contrato es del Tenant del contexto) y la línea Inbound las repite la función, que no se fía de la
/// aplicación. Una vez exigida la versión vista, se comprueba «Ya vinculado» antes de comparar versiones para responder
/// sin cotejar ni contar. La función repite ambas comprobaciones en el mismo orden con el contrato bloqueado.
/// <para>
/// <b>Solo un contrato abierto (R3-02, decisión de Chris del 2026-12-10).</b> Después de la Version, y antes de cotejar ni
/// contar: <see cref="ContratoAcceso.EstaAbierto"/>, es decir, estado efectivo Pendiente de confirmar, Activo o Suspendido y
/// sin cierre real. Un Cancelado o un Finalizado (también el Suspendido finalizado, que se muestra Finalizado) responde
/// <see cref="VinculoTenantContratistaErrores.ContratoCerrado"/>. La función aplica el mismo predicado con el contrato
/// bloqueado (migración <c>ExigeParNoRechazadoYContratoAbiertoInbound</c>) y, si lo ve cerrado, responde «sin coincidencia»
/// sin cotejar ni contar.
/// </para>
/// </summary>
public class VincularTenantContratistaCommandHandler(
    IContratoAccesoRepository repositorio, IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound,
    IVinculoContratoPorCif vinculo, IInvalidadorAlcance invalidadorAlcance)
    : IRequestHandler<VincularTenantContratistaCommand, Result>
{
    public async Task<Result> Handle(VincularTenantContratistaCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        var contrato = await repositorio.ObtenerPorIdAsync(request.ContratoAccesoId, cancellationToken);
        if (contrato is null || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return Result.Fallo(VinculoTenantContratistaErrores.NoEncontrado);

        if (request.Version == Guid.Empty)
            return Result.Fallo(ContratoAccesoErrores.VersionRequerida);

        // «Ya vinculado» antes de comparar versiones, como hace la función: es un resultado propio (maqueta de Vincular, n.º 14)
        // aunque la pantalla tuviera una Version anterior, que es lo normal si otra persona acaba de vincularlo.
        if (contrato.TenantContratistaId is not null)
            return Result.Fallo(VinculoTenantContratistaErrores.YaVinculado);

        if (ConcurrenciaOptimista.Verificar(contrato, request.Version, "este contrato de acceso") is { } conflicto)
            return Result.Fallo(conflicto);

        if (!contrato.EstaAbierto)
            return Result.Fallo(VinculoTenantContratistaErrores.ContratoCerrado);

        return await vinculo.VincularAsync(contrato.Id, contrato.Version, request.CifConfirmado, ct =>
        {
            // La función puede haber esperado el bloqueo. Se descarta el ámbito efectivo anterior en cada intento.
            invalidadorAlcance.Invalidar();
            return ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, ct);
        }, cancellationToken) switch
        {
            ResultadoVinculoPorCif.FueraDeCartera => Result.Fallo(VinculoTenantContratistaErrores.NoEncontrado),
            ResultadoVinculoPorCif.Vinculado => Result.Exito(),
            ResultadoVinculoPorCif.YaVinculado => Result.Fallo(VinculoTenantContratistaErrores.YaVinculado),
            ResultadoVinculoPorCif.CifModificado => Result.Fallo(VinculoTenantContratistaErrores.CifModificado),
            ResultadoVinculoPorCif.ConflictoVersion => Result.Fallo(VinculoTenantContratistaErrores.Conflicto),
            ResultadoVinculoPorCif.LimiteSuperado => Result.Fallo(CotejoCifErrores.LimiteSuperado),
            ResultadoVinculoPorCif.Denegado => Result.Fallo(AutorizacionInboundErrores.SinCapacidad),
            _ => Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia),
        };
    }
}
