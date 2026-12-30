using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.CatalogoBase;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato;
using CaeManager.Application.Inbound.ContratosAcceso.QueSeLePedira;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Riesgos;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;

/// <param name="ClienteEmpresarialId">El Cliente empresarial titular del Centro; tiene que ser el <c>ClienteId</c> del Centro.</param>
/// <param name="EmpresaContratistaId">La Empresa contraparte local que representa a la Empresa contratista en este Tenant.</param>
/// <param name="FechaFin">Fin contratado; null = indefinido.</param>
/// <param name="Condiciones">Tipo, propia actividad, nivel máximo de subcontrata y cupos (B-05); null = sin fijar.</param>
/// <param name="ContactoNombre">
/// Nombre de la persona de contacto de la Empresa contratista. Obligatorio (DECISION_LOG 2026-11-13): sin él el alta falla.
/// Es opcional en la firma solo para no romper a los llamadores que construyen el comando por posición.
/// </param>
/// <param name="ContactoCorreo">Correo de esa persona, obligatorio como el nombre.</param>
[AreaDelEncargo("ContratosAcceso")]
public record CrearContratoAccesoCommand(
    Guid ClienteEmpresarialId, Guid CentroId, Guid EmpresaContratistaId, DateOnly FechaInicio, DateOnly? FechaFin, string? Notas,
    CondicionesContratoAccesoDatos? Condiciones = null, string? ContactoNombre = null, string? ContactoCorreo = null)
    : ICommand<Guid>, IComandoInbound
{
    /// <summary>Una clave por intención de alta, compartida por todos sus Centros y conservada al reintentar.</summary>
    public Guid OperacionAltaId { get; init; } = IdentificadorEntidad.Nuevo();

    public IReadOnlyList<Guid> ActividadIds { get; init; } = [];
    public SeleccionRiesgosContrato? RiesgosDeOrigen { get; init; }

    /// <summary>
    /// Nombre del contrato. Obligatorio si la Empresa contratista ya tiene otro en vigor en ese Centro, salvo al asignarla a un
    /// contrato general, que conserva el suyo.
    /// </summary>
    public string? Nombre { get; init; }

    /// <summary>El contrato nace como contrato general del Centro. Solo puede haber uno en cada fecha.</summary>
    public bool ComoContratoGeneral { get; init; }

    /// <summary>
    /// El contrato general del Centro al que se asigna la Empresa contratista. Rigen sus fechas, condiciones y nombre, y se
    /// ignoran las fechas del contrato propio. Solo Periodo puede acotar la Participación.
    /// </summary>
    public Guid? AsignarAContratoGeneralId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PeriodoEnGeneral? Periodo { get; init; }

    /// <summary>Cambios de requisitos solo para este contrato (paso «Requisitos y control»).</summary>
    public RequisitosDelAlta Requisitos { get; init; } = new();

    internal static bool SeleccionValida(IReadOnlyList<Guid>? ids) =>
        ids is { Count: <= ObtenerQueSeLePediraInboundQuery.MaximoDeActividadesORiesgos }
        && !ids.Contains(Guid.Empty) && ids.Distinct().Count() == ids.Count;

    /// <summary>Selección editable en la fecha de origen. El alta comprueba el catálogo de nuevo.</summary>
    public CrearContratoAccesoCommand ConActividadesDe(ContratoAccesoDto origen, DateOnly diaOrigen)
    {
        ArgumentNullException.ThrowIfNull(origen);
        if (origen.Actividades is null)
            throw new InvalidOperationException("Consulta las Actividades de la ficha antes de copiarlas.");
        if (origen.Estado is not (EstadoContratoAcceso.Activo or EstadoContratoAcceso.Finalizado))
            throw new InvalidOperationException("Elige un contrato de acceso activo o finalizado para copiar Actividades vigentes.");
        if (origen.CentroId != CentroId || origen.ClienteEmpresarialId != ClienteEmpresarialId)
            throw new ArgumentException("La ficha debe corresponder al mismo Centro y Cliente empresarial.", nameof(origen));
        if (diaOrigen < origen.FechaInicio || diaOrigen > origen.FechaFin || diaOrigen > origen.FechaCierreReal)
            throw new ArgumentOutOfRangeException(nameof(diaOrigen), "Elige un día dentro del periodo del contrato de origen.");
        return this with
        {
            ActividadIds = origen.Actividades
                .Where(a => !a.Anulada && a.PrimerDia <= diaOrigen && (a.UltimoDia is null || a.UltimoDia >= diaOrigen))
                .Select(a => a.ActividadId).Distinct().Order().ToArray()
        };
    }

    public ObtenerQueSeLePediraInboundQuery PrepararConsultaDeRequisitos(string? paisEmpresaContratista = null) =>
        ObtenerQueSeLePediraInboundQuery.DeUnContratoHipotetico(CentroId, ActividadIds.ToArray(),
            paisEmpresaContratista: paisEmpresaContratista);

    /// <summary>
    /// Prepara un alta editable desde una ficha ya autorizada. Conserva el Centro y las condiciones estructuradas.
    /// El motivo de los cupos puede identificar a la Empresa anterior y se vuelve a pedir cuando hay cupos.
    /// El alta ordinaria comprueba la cartera y la elegibilidad de la nueva Empresa contratista.
    /// </summary>
    public static CrearContratoAccesoCommand DesdeFicha(ContratoAccesoDto origen, Guid empresaContratistaId,
        DateOnly inicio, DateOnly? fin, string contactoNombre, string contactoCorreo, string? motivoCupo = null)
    {
        ArgumentNullException.ThrowIfNull(origen);
        var condiciones = new CondicionesContratoAccesoDatos(origen.Tipo, origen.PropiaActividad,
            origen.NivelMaxSubcontrata, origen.CupoTrabajadores, origen.CupoSubcontratas, motivoCupo, origen.CupoTrabajadoresSubcontratista);
        return new CrearContratoAccesoCommand(origen.ClienteEmpresarialId, origen.CentroId, empresaContratistaId,
            inicio, fin, null, condiciones, contactoNombre, contactoCorreo);
    }
}

public class CrearContratoAccesoCommandValidator : AbstractValidator<CrearContratoAccesoCommand>
{
    public CrearContratoAccesoCommandValidator()
    {
        RuleFor(c => c.OperacionAltaId).NotEmpty();
        RuleFor(c => c.ActividadIds).Must(CrearContratoAccesoCommand.SeleccionValida)
            .WithMessage("Revisa la selección de Actividades del contrato de acceso.");
        RuleFor(c => c.Nombre).Must(n => n is null || n.Trim().Length <= ContratoAcceso.LongitudMaximaNombre)
            .WithMessage(ContratoAccesoErrores.NombreDemasiadoLargo.Mensaje);
        RuleFor(c => c.AsignarAContratoGeneralId).Null().When(c => c.ComoContratoGeneral)
            .WithMessage("Elige entre asignar la Empresa contratista al contrato general o crear uno.");
        RuleFor(c => c.Requisitos).NotNull().SetValidator(new RequisitosDelAltaValidator());
        RuleFor(c => c.ClienteEmpresarialId).NotEmpty().WithMessage("Selecciona la Empresa que recibe el servicio.");
        RuleFor(c => c.CentroId).NotEmpty().WithMessage("Selecciona un Centro de trabajo.");
        RuleFor(c => c.EmpresaContratistaId).NotEmpty().WithMessage("Selecciona una Empresa contratista.");
        RuleFor(c => c.EmpresaContratistaId).NotEqual(c => c.ClienteEmpresarialId)
            .WithMessage("La Empresa contratista debe ser distinta de la que recibe el servicio.");
        RuleFor(c => c.FechaFin).GreaterThanOrEqualTo(c => c.FechaInicio).When(c => c.FechaFin is not null)
            .WithMessage("La fecha de fin no puede ser anterior a la de inicio.");
        RuleFor(c => c.Notas).MaximumLength(ContratoAcceso.LongitudMaximaNotas);
        RuleFor(c => c.Condiciones!).SetValidator(new CondicionesContratoAccesoDatosValidator()).When(c => c.Condiciones is not null);

        // B-06: el contacto de la Empresa contratista es obligatorio siempre en el alta (DECISION_LOG 2026-11-13). Las
        // longitudes se miden sobre el valor recortado, que es lo que guarda el dominio, y el formato del correo es la regla
        // común de CorreoDeContacto, la misma que aplican el handler y ContratoAcceso.EstablecerContacto.
        RuleFor(c => c.ContactoNombre)
            .Must(n => !string.IsNullOrWhiteSpace(n)).WithMessage(ContratoAccesoErrores.ContactoNombreObligatorio.Mensaje)
            .Must(n => n is null || n.Trim().Length <= ContratoAcceso.LongitudMaximaContactoNombre)
            .WithMessage(ContratoAccesoErrores.ContactoNombreDemasiadoLargo.Mensaje);
        RuleFor(c => c.ContactoCorreo)
            .Must(n => !string.IsNullOrWhiteSpace(n)).WithMessage(ContratoAccesoErrores.ContactoCorreoObligatorio.Mensaje)
            .Must(n => n is null || n.Trim().Length <= ContratoAcceso.LongitudMaximaContactoCorreo)
            .WithMessage(ContratoAccesoErrores.ContactoCorreoDemasiadoLargo.Mensaje);
        RuleFor(c => c.ContactoCorreo!).Cascade(CascadeMode.Stop)
            .EmailAddress().WithMessage(ContratoAccesoErrores.ContactoCorreoNoValido.Mensaje)
            .Must(c => CorreoDeContacto.TieneFormatoValido(c.Trim())).WithMessage(ContratoAccesoErrores.ContactoCorreoNoValido.Mensaje)
            .When(c => !string.IsNullOrWhiteSpace(c.ContactoCorreo));
    }
}

/// <summary>
/// Alta de un contrato de acceso. Dos contratos de la misma Empresa contratista en el mismo Centro pueden coexistir (D-20, ver
/// <see cref="ContratoAcceso"/>), y el segundo lleva nombre. Con <c>AsignarAContratoGeneralId</c>, la fila es la de la Empresa
/// contratista dentro del contrato general del Centro. Nace Activo hasta que la confirmación por Tenant TCE (B-09)
/// diga cuándo nace Pendiente de confirmar.
/// <para>
/// La Empresa contratista tiene que cumplir las condiciones de escritura del alta
/// (<see cref="AlcanceEmpresasContratistas.Elegibles"/>, B-06): una Empresa contraparte sin baja, no la Empresa propia, y dentro
/// del alcance de quien da el alta (con Asignación de Cartera, su cartera más las contraparte libres, sin rol de Outbound ni
/// Relación Empresarial; con papel Inbound, las contraparte libres y las Empresas contratistas de sus contratos de acceso; nunca
/// un Cliente empresarial ni una Subcontrata de Outbound fuera de eso, aunque no tengan ninguna Relación Empresarial). Una
/// Empresa fuera de ese universo, de otro Tenant o inexistente responde el mismo «no encontrado» que un Centro inexistente, sin
/// su Id ni su razón social. El Tenant se comprueba aquí también contra
/// <see cref="ITenantActual"/>, además del filtro global de EF y la RLS de <c>Empresas</c>.
/// </para>
/// <para>
/// El contacto de la Empresa contratista (nombre y correo) es obligatorio en toda alta (B-06; DECISION_LOG 2026-11-13) y se
/// guarda en el contrato (<see cref="ContratoAcceso.EstablecerContacto"/>). Lo comprueban con la misma regla el validador, el
/// handler, después de la autoridad, para no depender del pipeline, y el dominio: longitudes sobre el valor recortado y formato
/// del correo según <see cref="CorreoDeContacto"/>.
/// </para>
/// </summary>
public class CrearContratoAccesoCommandHandler(
    IContratoAccesoRepository repositorio, ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext,
    IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, ICurrentUserService currentUserService,
    ITenantActual tenantActual, IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound, ITransaccionDeComando transaccion,
    ICatalogoBaseQueryContext catalogo, IActividadContratoRepository actividades, TimeProvider reloj,
    IRiesgosContrato riesgos, IActorAuditoria auditoria, IInvalidadorAlcance invalidador, AplicadorRequisitosDelAlta requisitos)
    : IRequestHandler<CrearContratoAccesoCommand, Result<Guid>>
{
    public Task<Result<Guid>> Handle(CrearContratoAccesoCommand request, CancellationToken cancellationToken) =>
        CrearAsync(request, null, null, cancellationToken);

    internal async Task<Result<Guid>> CrearAsync(CrearContratoAccesoCommand request, int? indiceEnGrupo,
        IdentidadAltaContrato? grupo, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        if (request.OperacionAltaId == Guid.Empty)
            return Result.Fallo<Guid>(Error.Crear("ContratoAcceso.OperacionRequerida", "Falta la clave de la operación de alta."));

        // El alta agrupada ya confirma todos los Centros en una sola transacción.
        if (indiceEnGrupo is not null)
            return await CrearConCapacidadAsync(request, indiceEnGrupo, grupo!.Value, cancellationToken);

        var primerIntento = true;
        var id = Guid.Empty;
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            // La primera comprobación precede a la transacción. Cada reintento vuelve a comprobar la capacidad.
            if (!primerIntento && !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, ct))
                return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
            primerIntento = false;
            var creado = await CrearConCapacidadAsync(request, null, IdentidadAltaContrato.Individual(request), ct);
            if (creado.EsFallido)
                return Result.Fallo(creado.Error);
            id = creado.Valor;
            return Result.Exito();
        }, cancellationToken);

        return resultado.EsExitoso ? Result.Exito(id) : Result.Fallo<Guid>(resultado.Error);
    }

    private async Task<Result<Guid>> CrearConCapacidadAsync(
        CrearContratoAccesoCommand request, int? indiceEnGrupo, IdentidadAltaContrato identidad, CancellationToken cancellationToken)
    {
        // Un único error para «no existe», «está dado de baja» y «no lo ves», sea el Cliente empresarial, el Centro o la
        // Empresa contratista: la respuesta no sirve de oráculo de qué Empresas o Centros hay en el Tenant ni fuera del
        // alcance del actor.
        var noEncontrado = ContratoAccesoErrores.CentroNoEncontrado;

        // Solo los rechazos del propio Centro señalan su posición en el alta agrupada.
        Result<Guid> RechazarCentro(Error error) => Result.Fallo<Guid>(indiceEnGrupo is { } indice
            ? CrearContratosAccesoCommand.FalloEnCentro(indice, error) : error);

        // Dar de alta es gestionar: verlo no basta, y el Centro tiene que estar también al alcance de quien lo pide.
        if (!await ContratoAccesoAutorizacion.GestionableAsync(request.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return Result.Fallo<Guid>(noEncontrado);

        var centros = centrosContext.Centros
            .Where(c => c.Id == request.CentroId && !c.EstaEliminado)
            .Select(c => new { c.ClienteId });
        var centro = await centros.FirstOrDefaultAsync(cancellationToken);

        if (centro is null)
            return RechazarCentro(noEncontrado);

        if (centro.ClienteId != request.ClienteEmpresarialId)
        {
            // Decir «no pertenece» de un Centro cuyo Cliente empresarial no ves confirmaría que ese Centro existe.
            if (!await ContratoAccesoAutorizacion.VisibleAsync(centro.ClienteId, alcanceDatos, cancellationToken))
                return RechazarCentro(noEncontrado);
            return RechazarCentro(Error.Crear(
                "ContratoAcceso.CentroNoPerteneceACliente", "Este Centro de trabajo no pertenece al Cliente seleccionado."));
        }

        if (!await alcanceDatos.CentroVisibleAsync(request.CentroId, cancellationToken))
            return RechazarCentro(noEncontrado);

        // La Empresa contratista debe cumplir B-06 aunque figure en el selector por A-2 (DECISION_LOG, 2026-12-12).
        // Además del filtro global y la RLS, se comprueba el Tenant propietario. Sin él se deniega el alta.
        // La autoridad sobre el contrato sigue siendo la del Cliente empresarial (ver ContratoAccesoAutorizacion).
        // Si ambas Empresas coinciden, el validador lo indica en el campo y aquí se devuelve el error genérico.
        if (tenantActual.TenantId is not { } tenantId || request.EmpresaContratistaId == request.ClienteEmpresarialId)
            return Result.Fallo<Guid>(noEncontrado);

        // Esperar antes de resolver B-06 y las Actividades. La Participación nueva no puede
        // servir de prueba de que la Empresa contratista ya era elegible.
        var actorDeCopia = Guid.Empty;
        if (request.RiesgosDeOrigen is not null)
        {
            if (indiceEnGrupo is not null || await currentUserService.ObtenerUsuarioActualIdAsync() is not { } actor
                || actor == Guid.Empty || !await PermitidoAsync(actor))
                return Result.Fallo<Guid>(noEncontrado);
            actorDeCopia = actor;
        }

        // El segundo envío espera al primero. Bajo READ COMMITTED ya ve su resultado.
        await repositorio.BloquearVigenciaDelCentroAsync(request.CentroId, cancellationToken);
        invalidador.Invalidar();
        if (tenantActual.TenantId != tenantId
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            || !await ContratoAccesoAutorizacion.GestionableAsync(request.ClienteEmpresarialId, alcanceDatos, cancellationToken)
            || !await alcanceDatos.CentroVisibleAsync(request.CentroId, cancellationToken)
            || (actorDeCopia != Guid.Empty && !await PermitidoAsync(actorDeCopia)))
            return Result.Fallo<Guid>(noEncontrado);
        if (!centro.Equals(await centros.FirstOrDefaultAsync(cancellationToken)))
            return RechazarCentro(noEncontrado);

        var idsElegibles = await AlcanceEmpresasContratistas.IdsElegiblesAsync(
            alcanceDatos, currentUserService, contratosContext.ContratosAcceso, cancellationToken);
        var contratistaElegible = await AlcanceEmpresasContratistas
            .Elegibles(empresasContext.Empresas, empresasContext.RelacionesEmpresariales, idsElegibles)
            .AnyAsync(e => e.Id == request.EmpresaContratistaId && e.TenantId == tenantId, cancellationToken);
        if (!contratistaElegible)
            return Result.Fallo<Guid>(noEncontrado);

        var anterior = await contratosContext.ContratosAcceso.AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.OperacionAltaId == request.OperacionAltaId
                && c.PosicionAlta == identidad.Posicion)
            .Select(c => new { c.Id, c.CentroId, c.ClienteEmpresarialId, c.EmpresaContratistaId, c.HuellaAlta })
            .SingleOrDefaultAsync(cancellationToken);
        if (anterior is not null)
            return anterior.HuellaAlta == identidad.Huella && anterior.CentroId == request.CentroId
                && anterior.ClienteEmpresarialId == request.ClienteEmpresarialId && anterior.EmpresaContratistaId == request.EmpresaContratistaId
                ? Result.Exito(anterior.Id)
                : Result.Fallo<Guid>(IdentidadAltaContrato.Conflicto);

        var condiciones = (request.Condiciones ?? new CondicionesContratoAccesoDatos()).ADominio();
        if (!condiciones.EsExitoso)
            return Result.Fallo<Guid>(condiciones.Error);

        // El contacto se repite aquí, después de la autoridad: el handler no depende de que el pipeline haya ejecutado el
        // validador, y el dominio lanza en vez de devolver un fallo. Misma regla que el validador: longitudes sobre el valor
        // recortado y formato del correo según CorreoDeContacto.
        if (string.IsNullOrWhiteSpace(request.ContactoNombre))
            return Result.Fallo<Guid>(ContratoAccesoErrores.ContactoNombreObligatorio);
        if (request.ContactoNombre.Trim().Length > ContratoAcceso.LongitudMaximaContactoNombre)
            return Result.Fallo<Guid>(ContratoAccesoErrores.ContactoNombreDemasiadoLargo);
        if (string.IsNullOrWhiteSpace(request.ContactoCorreo))
            return Result.Fallo<Guid>(ContratoAccesoErrores.ContactoCorreoObligatorio);
        var correo = request.ContactoCorreo.Trim();
        if (correo.Length > ContratoAcceso.LongitudMaximaContactoCorreo)
            return Result.Fallo<Guid>(ContratoAccesoErrores.ContactoCorreoDemasiadoLargo);
        if (!CorreoDeContacto.TieneFormatoValido(correo))
            return Result.Fallo<Guid>(ContratoAccesoErrores.ContactoCorreoNoValido);

        if (request.Nombre?.Trim().Length > ContratoAcceso.LongitudMaximaNombre)
            return Result.Fallo<Guid>(ContratoAccesoErrores.NombreDemasiadoLargo);
        var propuesto = request.AsignarAContratoGeneralId is { } generalId
            ? await EnGeneralAsync(request, generalId, cancellationToken)
            : await PropioAsync(request, condiciones.Valor, cancellationToken);
        if (propuesto.EsFallido)
            return RechazarCentro(propuesto.Error);
        var contrato = propuesto.Valor;
        contrato.IdentificarAlta(request.OperacionAltaId, identidad.Posicion, identidad.Huella);
        contrato.EstablecerContacto(request.ContactoNombre, request.ContactoCorreo);
        var ids = request.ActividadIds?.ToArray();
        if (ids is null || !CrearContratoAccesoCommand.SeleccionValida(ids))
            return Result.Fallo<Guid>(ActividadContratoErrores.Invalida("Revisa las Actividades seleccionadas."));
        if (ids.Length > 0)
        {
            if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
                return Result.Fallo<Guid>(ContratoAccesoErrores.SinUsuario);
            var seleccion = await catalogo.CatalogoActividades.Where(a => ids.Contains(a.Id) && a.Activa)
                .ToListAsync(cancellationToken);
            if (seleccion.Count != ids.Length)
                return Result.Fallo<Guid>(ActividadContratoErrores.ActividadNoEncontrada);

            var hoy = DiaDeNegocio.De(reloj.GetUtcNow().UtcDateTime);
            ActividadContrato[] altas;
            try
            {
                contrato.ExigirAjustable(AnadirActividadContratoCommandHandler.PrimerDiaDelAlta(contrato, null, hoy), null);
                altas = seleccion.Select(a =>
                    AnadirActividadContratoCommandHandler.AltaEnContrato(contrato, a, usuarioId, null, hoy)).ToArray();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Result.Fallo<Guid>(ActividadContratoErrores.Invalida(ex.Message));
            }
            foreach (var alta in altas)
                actividades.Agregar(alta);
        }
        if (request.RiesgosDeOrigen is { } seleccionRiesgos)
        {
            var invalido = GestionarRiesgoContratoCommandHandler.Invalido;
            var tipos = await seleccionRiesgos.ResolverAsync(contrato, tenantId, contratosContext, catalogo, cancellationToken);
            if (tipos is null)
                return Result.Fallo<Guid>(invalido);
            var hoy = DiaDeNegocio.De(reloj.GetUtcNow());
            try
            {
                contrato.ExigirAjustable(hoy < contrato.FechaInicio ? contrato.FechaInicio : hoy, null);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Result.Fallo<Guid>(invalido);
            }
            foreach (var tipo in tipos)
                riesgos.Agregar(RiesgoContrato.Proponer(contrato.Id, tipo, actorDeCopia, null));
            repositorio.Agregar(contrato);
            try
            {
                if (await GuardarAltaAsync() is { } choque)
                    return RechazarCentro(choque);
            }
            catch (DbUpdateException ex) when (SeleccionRiesgosContrato.CatalogoRetirado(ex))
            {
                return Result.Fallo<Guid>(invalido);
            }
            if (DiaDeNegocio.De(reloj.GetUtcNow()) != hoy || !await PermitidoAsync(actorDeCopia))
                return Result.Fallo<Guid>(invalido);
        }
        else
        {
            repositorio.Agregar(contrato);
            if (await GuardarAltaAsync() is { } choque)
                return RechazarCentro(choque);
        }

        if (request.Requisitos is not { Vacio: true })
        {
            if (request.Requisitos is null || await currentUserService.ObtenerUsuarioActualIdAsync() is not { } autor || autor == Guid.Empty)
                return Result.Fallo<Guid>(ContratoAccesoErrores.SinUsuario);
            var aplicados = await requisitos.AplicarAsync(contrato, request.Requisitos, autor, cancellationToken);
            if (aplicados.EsFallido)
                return RechazarCentro(aplicados.Error);
        }

        return Result.Exito(contrato.Id);

        async Task<Error?> GuardarAltaAsync()
        {
            try
            {
                return await ContratoGeneral.GuardarAsync(contrato, unitOfWork, cancellationToken);
            }
            catch (DbUpdateException ex) when (IdentidadAltaContrato.EsColision(ex))
            {
                // Centros diferentes con la misma operación o baja lógica que oculta el resultado.
                return IdentidadAltaContrato.Conflicto;
            }
        }

        // El resto del alta (Actividades, riesgos, contacto y requisitos) es igual en los dos: cada Empresa contratista tiene su fila.
        async Task<Result<ContratoAcceso>> EnGeneralAsync(CrearContratoAccesoCommand alta, Guid generalId, CancellationToken ct)
        {
            if (alta.ComoContratoGeneral)
                return Result.Fallo<ContratoAcceso>(ContratoAccesoErrores.GeneralNoEncontrado);
            // Con la vigencia del Centro bloqueada, un cambio de fechas o de condiciones del contrato general ya se ve aquí o espera.
            var filas = await repositorio.ReleerAbiertosDelGeneralAsync(generalId, cancellationToken: ct);
            var hoy = DiaDeNegocio.De(reloj.GetUtcNow());
            if (filas.FirstOrDefault() is not { } referencia || referencia.TenantId != tenantId
                || referencia.CentroId != alta.CentroId || referencia.ClienteEmpresarialId != alta.ClienteEmpresarialId
                || referencia.FinComun < hoy)
                return Result.Fallo<ContratoAcceso>(ContratoAccesoErrores.GeneralNoEncontrado);
            if (filas.Any(f => f.EmpresaContratistaId == alta.EmpresaContratistaId))
                return Result.Fallo<ContratoAcceso>(ContratoAccesoErrores.EmpresaYaEnGeneral);
            if (alta.Periodo is { } periodo && (periodo.Fin < hoy || !periodo.CabeEn(referencia.InicioComun, referencia.FinComun)))
                return PeriodoInvalido();
            return Result.Exito(ContratoAcceso.CrearEnGeneral(referencia, alta.EmpresaContratistaId, alta.Notas, periodo: alta.Periodo));
        }

        static Result<ContratoAcceso> PeriodoInvalido() => Result.Fallo<ContratoAcceso>(
            Error.Crear("ContratoAcceso.PeriodoInvalido", "Revisa las fechas de la Participación en el contrato general."));

        async Task<Result<ContratoAcceso>> PropioAsync(
            CrearContratoAccesoCommand alta, CondicionesContratoAcceso condicionesDelAlta, CancellationToken ct)
        {
            if (alta.Periodo is { } periodo && (!alta.ComoContratoGeneral || periodo.Fin < DiaDeNegocio.De(reloj.GetUtcNow())
                || !periodo.CabeEn(alta.FechaInicio, alta.FechaFin)))
                return PeriodoInvalido();
            if (string.IsNullOrWhiteSpace(alta.Nombre))
            {
                // Con el Centro bloqueado, de dos altas a la vez sin nombre la segunda ya ve la primera.
                if (await ContratoGeneral.HayOtroVigenteAsync(contratosContext.ContratosAcceso, alta.CentroId,
                        alta.EmpresaContratistaId, null, DiaDeNegocio.De(reloj.GetUtcNow()), ct))
                    return Result.Fallo<ContratoAcceso>(ContratoAccesoErrores.NombreObligatorio);
            }
            return Result.Exito(ContratoAcceso.Crear(alta.ClienteEmpresarialId, alta.CentroId, alta.EmpresaContratistaId,
                alta.FechaInicio, alta.FechaFin, alta.Notas, condicionesDelAlta, nombre: alta.Nombre, general: alta.ComoContratoGeneral, periodo: alta.Periodo));
        }

        async Task<bool> PermitidoAsync(Guid usuario)
        {
            invalidador.Invalidar();
            return tenantActual.TenantId == tenantId && await currentUserService.ObtenerUsuarioActualIdAsync() == usuario
                && !await GuardaD12.HayImpersonacionAsync(auditoria)
                && await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
                && await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
                && await alcanceDatos.CentroVisibleAsync(request.CentroId, cancellationToken)
                && await ContratoAccesoAutorizacion.GestionableAsync(request.ClienteEmpresarialId, alcanceDatos, cancellationToken)
                && await contratosContext.CentrosVigentes.AnyAsync(c => c == request.CentroId, cancellationToken);
        }
    }
}
