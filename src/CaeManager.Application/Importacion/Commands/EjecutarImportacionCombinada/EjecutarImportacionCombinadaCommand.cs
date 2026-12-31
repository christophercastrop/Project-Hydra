using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.RelacionesEmpresariales;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Importacion;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Trabajadores;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Importacion.Commands.EjecutarImportacionCombinada;

/// <summary>
/// Escribe en la base de datos un plan ya analizado por
/// AnalizarPlantillaCombinadaQuery. <see cref="ReemplazarExistentes"/>
/// decide qué pasa con una fila que coincide con un registro que ya
/// existía: <c>true</c> sobrescribe sus campos con los del archivo (y, para
/// Empresa↔Cliente, reemplaza la lista de asociaciones exactamente como
/// venga en el archivo, salvo que este cite para la Empresa algún Cliente
/// que no se asocia: entonces no cierra ninguna; y nunca la de un Cliente con el que la Empresa siga teniendo
/// operación viva, según <see cref="IGuardDeCierreDeArista"/> o los Centros del propio archivo). Solo se hace si lo que
/// hay al confirmar es lo que anunció el plan: si no, no se escribe nada y se pide otro análisis. <c>false</c> (por defecto, el modo seguro) solo
/// rellena lo que esté vacío en el registro existente y solo AÑADE
/// asociaciones nuevas, nunca quita ni sobrescribe un dato ya presente.
///
/// Idempotencia bajo concurrencia: <c>Plan.OperacionId</c> se genera una sola vez al analizar y la
/// protege el índice único de <c>(TenantId, OperacionId)</c> de <see cref="OperacionImportacion"/>,
/// con el mismo diseño que <c>EjecutarImportacionCommand</c>: la marca de la operación se guarda en el
/// MISMO <c>SaveChangesAsync</c> que las altas, así que si dos confirmaciones de la misma operación
/// compiten, la perdedora choca en el índice y no escribe nada. Las claves naturales siguen haciendo
/// que subir otra vez el mismo archivo (otro análisis, otra operación) no duplique registros.
///
/// <see cref="IComandoDeAprovisionamiento" /> (PD-A3): forma parte del alta
/// planificada de contenido CAE en un tenant durante su aprovisionamiento
/// inicial — ver <c>AutorizacionEscrituraBehavior</c>.
/// </summary>
[AreaDelEncargo("Importacion")]
public record EjecutarImportacionCombinadaCommand(PlanImportacionCombinadaDto Plan, bool ReemplazarExistentes)
    : ICommand<ResultadoImportacionCombinadaDto>, IComandoDeAprovisionamiento, Common.ILecturaRegistradaEnSesionPrivilegiada;

public record ResultadoImportacionCombinadaDto(
    int ClientesCreados,
    int ClientesActualizados,
    int EmpresasCreadas,
    int EmpresasActualizadas,
    int CentrosCreados,
    int CentrosActualizados,
    int TrabajadoresCreados,
    int TrabajadoresActualizados,
    IReadOnlyList<ItemImportacionDto> Advertencias,
    IReadOnlyList<ItemImportacionDto> Omitidos)
{
    /// <summary>
    /// Resultado de una confirmación que perdió la carrera de idempotencia o repitió una operación ya
    /// confirmada: no creó ni omitió nada, no es un fallo que reportar, es el mismo archivo ya importado.
    /// Mismo contrato que <see cref="EjecutarImportacion.ResultadoImportacionDto.YaEjecutada"/>.
    /// </summary>
    public static ResultadoImportacionCombinadaDto YaEjecutada() => new(0, 0, 0, 0, 0, 0, 0, 0, [],
        [new ItemImportacionDto("Importación", 0, "Archivo completo",
            "Esta importación ya se había confirmado antes (reintento o doble confirmación); no se ha vuelto a crear nada.")]);
}

/// <summary>
/// F3b — "Clientes" y "Empresas" del archivo escriben ahora en el mismo
/// agregado (<see cref="Empresa"/>): ya no hace falta <c>IClienteRepository</c>
/// ni <c>IClientesQueryContext</c>, solo <c>IEmpresaRepository</c>/
/// <c>IEmpresasQueryContext</c> para ambas hojas.
///
/// La hoja «Empresas» resuelve por razón social tanto las Empresas activas
/// como las que la hoja «Clientes» acaba de crear en la misma operación.
/// </summary>
public class EjecutarImportacionCombinadaCommandHandler(
    IEmpresaRepository empresaRepositorio,
    IRelacionEmpresarialRepository relacionEmpresarialRepositorio,
    ICentroRepository centroRepositorio,
    ITrabajadorRepository trabajadorRepositorio,
    ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext, ITrabajadoresQueryContext trabajadoresContext,
    IOperacionImportacionRepository operacionImportacionRepositorio,
    IAutorizacionEscrituraEfectiva autorizacionEscrituraEfectiva,
    IAlcanceDatosService alcanceDatos,
    ILimiteEmpresaPropia limiteEmpresaPropia,
    IRequisitosMinimosDeCentro requisitosMinimos,
    IGuardDeCierreDeArista guardDeCierre,
    IInvalidadorAlcance? invalidadorAlcance = null)
    : IRequestHandler<EjecutarImportacionCombinadaCommand, Result<ResultadoImportacionCombinadaDto>>
{
    /// <summary>La operación ya estaba guardada: la respuesta es un éxito para quien llama, pero su transacción se deshace.</summary>
    private bool operacionYaEjecutada;

    /// <summary>Par vigente Empresa propia→Cliente, en memoria durante la importación — value equality para poder hacer Remove.</summary>
    private sealed record ParEmpresaCliente(Guid EmpresaId, Guid ClienteId);

    // Restaura en Application el límite que ya expone ImportarCombinado.razor (@attribute [Authorize(Roles = ConCargaMasivaCsv)]):
    // sin este guard, cualquier llamador de MediatR que no sea esa página exacta podía importar como GestorCae, Consulta o Cliente. Mismos roles y ámbito por fila que EjecutarImportacionCommand.
    // IAutorizacionEscrituraEfectiva, no el literal "Administrador" — ver EjecutarImportacionCommand.
    public async Task<Result<ResultadoImportacionCombinadaDto>> Handle(
        EjecutarImportacionCombinadaCommand request, CancellationToken cancellationToken)
    {
        operacionYaEjecutada = false;
        var autoridad = await autorizacionEscrituraEfectiva.ObtenerAutoridadCargaMasivaAsync(cancellationToken);
        if (autoridad == AutoridadCargaMasiva.Ninguna)
            return Result.Fallo<ResultadoImportacionCombinadaDto>(ErroresCargaMasiva.SinAutoridad);

        var plan = request.Plan;

        // Reintento secuencial de la MISMA operación ya confirmada: se corta aquí, antes de reconstruir
        // nada. No es la defensa —es solo evitar trabajo—; la defensa es el índice único que protege el
        // guardado final.
        if (await operacionImportacionRepositorio.ExisteAsync(plan.OperacionId, cancellationToken))
            return ResultadoImportacionCombinadaDto.YaEjecutada();

        if (!request.ReemplazarExistentes)
            return await PrepararYConfirmarAsync(request, autoridad, cancellationToken);

        // Con «Reemplazar», lo que se lee para comparar con el plan, lo que se escribe y el guardado van en la misma transacción
        // y bajo el candado de Empresa propia: otra carga que reemplace, el alta de una Empresa propia o una baja de Empresa
        // esperan al COMMIT. Lo que se rastreó al analizar se suelta, para comparar con lo que hay ahora y no con aquello.
        Result<ResultadoImportacionCombinadaDto>? procesado = null;
        var serializado = await limiteEmpresaPropia.SerializarAsync(async ct =>
        {
            operacionImportacionRepositorio.DescartarPendientes();
            invalidadorAlcance?.Invalidar();
            // Antes de comparar: la segunda de dos confirmaciones de la misma operación vería lo que creó la primera y
            // respondería que los datos han cambiado.
            if (await operacionImportacionRepositorio.ExisteAsync(plan.OperacionId, ct))
            {
                operacionYaEjecutada = true;
                procesado = ResultadoImportacionCombinadaDto.YaEjecutada();
            }
            else
            {
                procesado = await PrepararYConfirmarAsync(request, autoridad, ct);
            }

            if (procesado.EsFallido) return Result.Fallo(procesado.Error);
            return operacionYaEjecutada ? Result.Fallo(ErrorYaEjecutada) : Result.Exito();
        }, cancellationToken);
        return serializado.EsExitoso || operacionYaEjecutada || procesado is { EsFallido: true }
            ? procesado!
            : Result.Fallo<ResultadoImportacionCombinadaDto>(serializado.Error);
    }

    private static readonly Error ErrorYaEjecutada = Error.Crear("Importacion.YaEjecutada", "Esta importación ya se había ejecutado.");

    private async Task<Result<ResultadoImportacionCombinadaDto>> PrepararYConfirmarAsync(
        EjecutarImportacionCombinadaCommand request, AutoridadCargaMasiva autoridad, CancellationToken cancellationToken)
    {
        var plan = request.Plan;

        // Z5-7: el índice único de CIF incluye las Empresas dadas de baja del Tenant propietario;
        // una fila que coincida con una baja abortaría el guardado con un error genérico.
        // Con un ámbito de Clientes empresariales acotado, ese error propio delataría que existe una Empresa dada de baja con
        // ese CIF (un dato que el acto no ve): la fila se omite con el motivo uniforme de fuera de ámbito y el nombre queda
        // fijado a esa Empresa para que las filas que lo citen lo traten igual que a un Cliente existente fuera de ámbito.
        // Si el acto ve todos los Clientes empresariales (Total, Acotada sin restricción de Clientes, o Asignación de Cartera
        // universal aunque se exprese como lista explícita) no hay nada que ocultar y se conserva el error accionable
        // («Restáurala antes de importar»): ver AmbitoCargaMasiva.PuedeNombrarCliente.
        var ambitoDeBajas = await AmbitoCargaMasiva.ResolverAsync(autoridad, alcanceDatos, cancellationToken);
        var identidades = plan.Clientes.Count == 0 && plan.Empresas.Count == 0 && plan.ClientesOmitidos is not { Count: > 0 }
            ? null
            : await CatalogoIdentidadesEmpresa.CargarAsync(empresaRepositorio, cancellationToken);
        Dictionary<string, Guid>? cifsDeBaja = null;
        foreach (var fila in plan.Clientes)
        {
            var duplicada = identidades!.DuplicadaPorCif(fila.Cif);
            if (duplicada?.EstaEliminado != true) continue;
            if (ambitoDeBajas.PuedeNombrarCliente(duplicada.Id))
                return Result.Fallo<ResultadoImportacionCombinadaDto>(DuplicadosEmpresa.ErrorDeBajaEnImportacion(fila.Cif));
            (cifsDeBaja ??= [])[fila.Cif.Trim().ToUpperInvariant()] = duplicada.Id;
        }

        try
        {
            return await ConstruirYConfirmarAsync(request, autoridad, identidades, cifsDeBaja, cancellationToken);
        }
        catch
        {
            // Blazor Server comparte un único DbContext por circuito (el mismo que usa
            // RegistrarHistorialImportacionCommand justo después): una excepción a mitad de construir el
            // plan dejaría entidades en estado Added —incluida la marca de la operación— que ese guardado
            // no relacionado intentaría persistir. Ver IOperacionImportacionRepository.DescartarPendientes.
            operacionImportacionRepositorio.DescartarPendientes();
            throw;
        }
    }

    private async Task<Result<ResultadoImportacionCombinadaDto>> ConstruirYConfirmarAsync(
        EjecutarImportacionCombinadaCommand request, AutoridadCargaMasiva autoridad, CatalogoIdentidadesEmpresa? identidades,
        Dictionary<string, Guid>? cifsDeBaja, CancellationToken cancellationToken)
    {
        var plan = request.Plan;
        var ambito = await AmbitoCargaMasiva.ResolverAsync(autoridad, alcanceDatos, cancellationToken);
        var recortaClientes = ambito.Recorta(EntidadDelAmbito.Cliente);
        var recortaEmpresas = ambito.Recorta(EntidadDelAmbito.Empresa);
        operacionImportacionRepositorio.Agregar(OperacionImportacion.Registrar(plan.OperacionId));

        var reemplazar = request.ReemplazarExistentes;
        var omitidosEnEscritura = new List<ItemImportacionDto>();
        var advertenciasEnEscritura = new List<ItemImportacionDto>();
        var ahora = DateTime.UtcNow;

        // Lo que se aceptó reemplazar es lo que el plan anunció: si un registro dado por nuevo ya existe, o al revés, no se escribe
        // nada y se pide otro análisis. Se llama con la fila ya resuelta y dentro del ámbito, para no delatar lo que quien carga
        // no ve. «Completar» también exige la misma Empresa empleadora al vincular a un Trabajador.
        var planDesfasado = false;
        void Contrastar(bool anunciadoComoExistente, bool existe) =>
            planDesfasado |= reemplazar && anunciadoComoExistente != existe;

        var empresasActivas = await empresasContext.Empresas.ToListAsync(cancellationToken);
        var clientesPorCif = empresasActivas
            .Where(e => e.Cif != null)
            .ToDictionary(e => e.Cif!, StringComparer.OrdinalIgnoreCase);

        // Empresas y Centros citan al Cliente empresarial por nombre. Reemplazar puede cambiarlo.
        // Fusionar conserva el que hay en la base y no admite el del archivo como segundo nombre.
        //
        // La semilla sale del discriminador de Cliente empresarial —
        // EsCritico != null, el mismo que usan ObtenerClientesQuery, el handler
        // hermano de la Plantilla de Clientes y el ANÁLISIS de esta misma
        // plantilla (ClosedXmlPlantillaCombinadaService.AnalizarAsync)— y no de
        // "tener CIF", que no es un rol: lo tienen también Empresas propias y
        // Subcontratas, y un Cliente empresarial puede perderlo
        // (Empresa.Actualizar admite cif nulo sin tocar EsCritico). Sembrar
        // esto desde clientesPorCif desalineaba los dos lados en ambas
        // direcciones: un Cliente empresarial sin CIF que el análisis prometía
        // se omitía al escribir, y una Subcontrata con CIF que el análisis
        // rechazaba podía recibir centros aquí.
        // C-06: dos Clientes empresariales que solo difieren en mayúsculas dejan el nombre AMBIGUO (el último que
        // se cargara ganaba, al azar). La hoja Clientes, que identifica por CIF, sí fija a qué Cliente se refiere
        // el nombre que declara.
        var clientesIdPorRazonSocial = new CatalogoPorNombre<Guid> { EsVisible = ambito.Cliente };
        foreach (var cliente in empresasActivas.Where(e => e.EsCritico != null))
            clientesIdPorRazonSocial.Agregar(cliente.RazonSocial, cliente.Id);

        // Las Empresas (también en posición de Cliente empresarial) que crea esta carga, y las que usan sus Centros nuevos.
        var empresasDeEstaCarga = new HashSet<Guid>();
        var empresasDeCentrosNuevos = new HashSet<Guid>();

        var clientesCreados = 0;
        var idsDeClientesCreados = new HashSet<Guid>();
        var idsDeClientesRenombrados = new HashSet<Guid>();
        var nombresAntesDeRenombrar = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clientesActualizados = 0;

        // Una razón social que IX_Empresas_TenantId_RazonSocial rechazaría (otra Empresa del Tenant
        // propietario, también dada de baja, u otra fila de esta hoja que ya la escribe) no se aplica:
        // la fila se omite con su causa (éxito parcial, DCR-12 B). Un return a mitad del plan dejaría
        // en el DbContext del circuito los cambios ya hechos. La consulta solo ve la base, así que las
        // razones sociales que esta hoja ya escribe se llevan aparte.
        var razonesSocialesEscritas = new HashSet<string>(StringComparer.Ordinal);
        Error? RazonSocialOcupada(string razonSocial, Guid? excluirId) =>
            razonesSocialesEscritas.Contains(razonSocial.Trim())
                ? DuplicadosEmpresa.ErrorRazonSocialDuplicada(dadaDeBaja: false)
                : identidades!.ComprobarRazonSocial(razonSocial, excluirId);

        foreach (var fila in plan.Clientes)
        {
            if (cifsDeBaja is not null && cifsDeBaja.TryGetValue(fila.Cif.Trim().ToUpperInvariant(), out var idDeBaja))
            {
                Contrastar(fila.YaExiste, existe: false);
                clientesIdPorRazonSocial.Fijar(fila.RazonSocial, idDeBaja);
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Clientes", fila.Fila, fila.RazonSocial, AmbitoCargaMasiva.Motivo("Este Cliente empresarial")));
                continue;
            }

            if (clientesPorCif.TryGetValue(fila.Cif.Trim().ToUpperInvariant(), out var existente))
            {
                // La Empresa propia es la titular de los Centros propios (issue 748) y no se registra como Cliente
                // empresarial, igual que rechaza EditarClienteCommand. La razón social que declara la fila queda rechazada:
                // si otro Cliente empresarial ya la lleva, las filas que la citan no pueden acabar escribiendo en él.
                // Va antes que el ámbito: la Empresa propia no está en la lista de Clientes de una autoridad acotada.
                if (existente.EsPropia)
                {
                    clientesIdPorRazonSocial.Rechazar(fila.RazonSocial);
                    omitidosEnEscritura.Add(new ItemImportacionDto("Clientes", fila.Fila, fila.RazonSocial,
                        ambito.PuedeNombrarCliente(existente.Id)
                            ? "Este CIF es el de la empresa de tu organización, que no puede ser también un Cliente."
                            : AmbitoCargaMasiva.Motivo("Este Cliente empresarial")));
                    continue;
                }

                if (!ambito.Cliente(existente.Id))
                {
                    clientesIdPorRazonSocial.Fijar(fila.RazonSocial, existente.Id);
                    omitidosEnEscritura.Add(new ItemImportacionDto(
                        "Clientes", fila.Fila, fila.RazonSocial, AmbitoCargaMasiva.Motivo("Este Cliente empresarial")));
                    continue;
                }

                Contrastar(fila.YaExiste, existe: true);
                if (reemplazar && fila.YaExiste && plan.ClientesAlAnalizar?.GetValueOrDefault(fila.Fila) != existente.Id)
                {
                    planDesfasado = true;
                    continue;
                }

                var altaComoCliente = existente.EsCritico is null;
                if (altaComoCliente && DatosAltaContraparte.ErrorDeAlta(fila.Cnae, fila.OrganizacionSpa) is { } motivoAlta)
                {
                    clientesIdPorRazonSocial.Rechazar(fila.RazonSocial);
                    omitidosEnEscritura.Add(new ItemImportacionDto("Clientes", fila.Fila, fila.RazonSocial, motivoAlta));
                    continue;
                }

                if (reemplazar && (existente.RazonSocial != fila.RazonSocial || existente.EsCritico != fila.EsCritico))
                {
                    if (RazonSocialOcupada(fila.RazonSocial, existente.Id) is { } razonSocialOcupada)
                    {
                        omitidosEnEscritura.Add(new ItemImportacionDto("Clientes", fila.Fila, fila.RazonSocial, razonSocialOcupada.Mensaje));
                        continue;
                    }
                    // El CIF es la clave con la que se encontró la Empresa, así que se reescribe el suyo: la importación
                    // nunca cambia un CIF (DECISION_LOG 2026-12-05, IUsoCifEmpresaContratista).
                    var nombreAnterior = existente.RazonSocial;
                    try
                    {
                        existente.ActualizarComoCliente(fila.RazonSocial, existente.Cif!, fila.EsCritico, existente.Notas);
                    }
                    catch (ArgumentException ex)
                    {
                        // El Cliente queda como estaba y el nombre del archivo no se registra: no llegó a ser el suyo.
                        omitidosEnEscritura.Add(new ItemImportacionDto("Clientes", fila.Fila, fila.RazonSocial, ex.Message));
                        continue;
                    }
                    razonesSocialesEscritas.Add(existente.RazonSocial);
                    idsDeClientesRenombrados.Add(existente.Id);
                    nombresAntesDeRenombrar.Add(nombreAnterior);
                    clientesActualizados++;
                }
                else if (!reemplazar && altaComoCliente)
                {
                    // El CIF es la clave natural de esta hoja, así que emparejar
                    // por él puede dar con una Empresa que todavía no es Cliente
                    // empresarial (una Subcontrata, típicamente: desde F3 ambas
                    // condiciones viven en la misma Empresa y no son
                    // excluyentes). Fusionar es "rellenar lo que está vacío sin
                    // sobrescribir nada" y la fila declara justamente eso, así
                    // que se fija EsCritico y NO se renombra. Sin esto, la
                    // Empresa quedaba indexada abajo como cliente sin serlo —
                    // la misma semántica "tener CIF es ser Cliente" que este
                    // handler dejó de usar— y sus Relaciones Empresariales
                    // nacían invisibles para `asociacionesActuales`, que filtra
                    // por EsCritico != null: ninguna importación posterior
                    // podía volver a cerrarlas.
                    try
                    {
                        existente.ActualizarComoCliente(existente.RazonSocial, existente.Cif!, fila.EsCritico, existente.Notas);
                    }
                    catch (ArgumentException ex)
                    {
                        omitidosEnEscritura.Add(new ItemImportacionDto("Clientes", fila.Fila, fila.RazonSocial, ex.Message));
                        continue;
                    }
                    clientesActualizados++;
                }

                if (altaComoCliente)
                    existente.CompletarAltaContraparte(fila.Cnae, fila.OrganizacionSpa);
                clientesIdPorRazonSocial.Fijar(fila.RazonSocial, existente.Id);
                continue;
            }

            Contrastar(fila.YaExiste, existe: false);
            if (RazonSocialOcupada(fila.RazonSocial, null) is { } razonSocialDeOtra)
            {
                omitidosEnEscritura.Add(new ItemImportacionDto("Clientes", fila.Fila, fila.RazonSocial, razonSocialDeOtra.Mensaje));
                continue;
            }

            try
            {
                var cliente = Empresa.CrearComoCliente(fila.RazonSocial, fila.Cif, fila.EsCritico, notas: null, ejecutivoUsuarioId: null);
                cliente.CompletarAltaContraparte(fila.Cnae, fila.OrganizacionSpa);
                empresaRepositorio.Agregar(cliente);
                empresasDeEstaCarga.Add(cliente.Id);
                razonesSocialesEscritas.Add(cliente.RazonSocial);
                clientesPorCif[fila.Cif.Trim().ToUpperInvariant()] = cliente;
                clientesIdPorRazonSocial.Fijar(fila.RazonSocial, cliente.Id);
                clientesCreados++;
                idsDeClientesCreados.Add(cliente.Id);
            }
            catch (ArgumentException ex)
            {
                omitidosEnEscritura.Add(new ItemImportacionDto("Clientes", fila.Fila, fila.RazonSocial, ex.Message));
            }
        }

        // La hoja Clientes identifica por CIF y las demás hojas, por nombre. Si una fila, escrita o no, da a un nombre un CIF y
        // ese nombre lleva a un Cliente con otro, las filas que lo citan no se resuelven: escribirían en el Cliente equivocado
        // y, con Reemplazar, le cerrarían Relaciones Empresariales. Se mira al final, con toda la hoja aplicada, y solo entre
        // Clientes dentro del ámbito: a los de fuera nadie llega por su nombre y el resultado no debe delatarlos. Lo mismo vale,
        // más abajo, para el nombre citado como Empresa.
        List<(string RazonSocial, string Cif, bool EnPlan)> declarados =
        [
            .. plan.Clientes.Select(c => (c.RazonSocial, c.Cif, true)),
            .. (plan.ClientesOmitidos ?? []).Select(c => (c.RazonSocial, c.Cif, false)),
        ];
        var nombresDeclarados = declarados.Select(d => d.RazonSocial).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var empresasConCifPorId = clientesPorCif.Values.ToDictionary(e => e.Id);

        bool CifIncompatible(Guid citadaId, string cif, bool enPlan)
        {
            var declarado = cif.Trim().ToUpperInvariant();
            if (empresasConCifPorId.TryGetValue(citadaId, out var citada))
                return !string.Equals(citada.Cif, declarado, StringComparison.OrdinalIgnoreCase);
            // Una fila del plan identifica por CIF. Con cartera acotada nunca se desvía a una homónima visible
            // sin CIF, tanto si el CIF está fuera de cartera (activo o de baja) como si está libre.
            if (enPlan && recortaClientes)
                return true;
            // Si el análisis descartó la fila, solo cuenta el CIF de otra Empresa que se pueda nombrar.
            if (clientesPorCif.TryGetValue(declarado, out var titular))
                return idsDeClientesCreados.Contains(titular.Id) || ambito.Cliente(titular.Id) || ambito.Empresa(titular.Id);
            return identidades!.DuplicadaPorCif(declarado) is { EstaEliminado: true } deBaja && ambito.PuedeNombrarCliente(deBaja.Id);
        }

        var nombresConOtroCif = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nombresSinAplicar = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (razonSocial, cif, enPlan) in declarados)
        {
            if (clientesIdPorRazonSocial.Buscar(razonSocial, out var citadoId) != ResultadoBusquedaPorNombre.Unico
                || !ambito.Cliente(citadoId))
                continue;
            if (CifIncompatible(citadoId, cif, enPlan))
                nombresConOtroCif.Add(razonSocial);
            else if (empresasConCifPorId.TryGetValue(citadoId, out var citada)
                && !string.Equals(citada.RazonSocial, razonSocial, StringComparison.OrdinalIgnoreCase))
                nombresSinAplicar.Add(razonSocial);
            else
                continue;
            clientesIdPorRazonSocial.Rechazar(razonSocial);
        }

        // Un nombre que solo se resuelve por el sistema tiene que llevar al mismo Cliente que al analizar. Si ya
        // no lleva a ninguno visible, la fila que lo cita se omite más abajo con su motivo, exista o no fuera del ámbito.
        foreach (var (nombre, idAlAnalizar) in plan.ClientesCitados ?? new Dictionary<string, Guid>())
            if (clientesIdPorRazonSocial.Buscar(nombre, out var idAhora) == ResultadoBusquedaPorNombre.Unico && ambito.Cliente(idAhora))
                planDesfasado |= reemplazar && idAhora != idAlAnalizar;

        // El Cliente que lleva el nombre está en el ámbito: decir que su CIF es otro no revela nada de fuera.
        string MotivoNombreRechazado(string nombre, string quePide)
        {
            if (nombresSinAplicar.Contains(nombre))
                return MotivosDeOmision.EmpresaDeFilaClienteSinImportar(nombre);
            return nombresConOtroCif.Contains(nombre)
                ? MotivosDeOmision.ClienteConOtroCif(nombre)
                : ambito.MotivoSinDistinguirExistencia(quePide, EntidadDelAmbito.Cliente, MotivoClienteConCifPropio(nombre));
        }

        // C-06: dos Empresas cuyas razones sociales solo difieren en mayúsculas (el índice único las distingue;
        // RestaurarEmpresa puede dejarlas así) son DOS entidades. Con TryAdd la importación elegía una al azar
        // (la que llegara primera) y colgaba de ella Centros y Trabajadores; ahora el nombre queda AMBIGUO y las
        // filas que lo citan se omiten con su causal. La misma Empresa leída dos veces (semilla de Clientes y
        // consulta) no es una homónima: se compara por Id.
        var empresasPorRazonSocial = new CatalogoPorNombre<Empresa>(
            EqualityComparer<Empresa>.Create((a, b) => a?.Id == b?.Id, e => e.Id.GetHashCode()))
        { EsVisible = e => ambito.Empresa(e.Id) };
        foreach (var cliente in clientesPorCif.Values)
            empresasPorRazonSocial.Agregar(cliente.RazonSocial, cliente);
        foreach (var empresa in empresasActivas)
            empresasPorRazonSocial.Agregar(empresa.RazonSocial, empresa);

        // Solo se rechaza el nombre de una Empresa dentro del ámbito, así que decir por qué no revela nada de fuera.
        var empresasConOtroCif = new List<string>();
        foreach (var (razonSocial, cif, enPlan) in declarados)
        {
            if (empresasPorRazonSocial.Buscar(razonSocial, out var citada) != ResultadoBusquedaPorNombre.Unico
                || !ambito.Empresa(citada!.Id) || !CifIncompatible(citada.Id, cif, enPlan))
                continue;
            empresasPorRazonSocial.Rechazar(razonSocial);
            empresasConOtroCif.Add(razonSocial);
        }

        // Al revalidar bajo el candado, la consulta vuelve a leer la vigencia en la base de datos.
        var relacionesVigentes = empresasContext.RelacionesEmpresariales
            .Where(r => r.VigenciaHasta == null)
            .Select(r => new { r.ProveedoraId, IdEmpresaEnPosicionDeClienteEmpresarial = r.ClienteId });

        async Task<bool> SiguenVigentesAsync(HashSet<ParEmpresaCliente> pares, CancellationToken ct)
        {
            var idsEmpresasProveedoras = pares.Select(p => p.EmpresaId).Distinct().ToList();
            var idsClientesEmpresariales = pares.Select(p => p.ClienteId).Distinct().ToList();
            var vigentes = await relacionesVigentes
                .Where(r => idsEmpresasProveedoras.Contains(r.ProveedoraId)
                    && idsClientesEmpresariales.Contains(r.IdEmpresaEnPosicionDeClienteEmpresarial))
                .Select(r => new ParEmpresaCliente(r.ProveedoraId, r.IdEmpresaEnPosicionDeClienteEmpresarial))
                .ToListAsync(ct);
            return pares.IsSubsetOf(vigentes);
        }

        // F4.2c — "actuales" sale de la arista, CLASIFICADA al eje Empresa
        // propia→Cliente. La clasificación protege dos cosas a la vez: una
        // contraparte soft-deleted (invisible por el filtro global de
        // Empresas) jamás entra en "actuales" y por tanto jamás se cierra
        // por ausencia en el archivo; y una fila de la hoja "Empresas" cuya
        // razón social coincida con una Subcontrata existente no puede
        // cerrar las aristas de esa Subcontrata — su proveedora no es
        // EsPropia, así que sus pares no están en esta lista.
        var asociacionesActuales = await (
            from r in relacionesVigentes
            join p in empresasContext.Empresas on r.ProveedoraId equals p.Id
            join c in empresasContext.Empresas on r.IdEmpresaEnPosicionDeClienteEmpresarial equals c.Id
            where p.EsPropia && c.EsCritico != null
            select new ParEmpresaCliente(r.ProveedoraId, r.IdEmpresaEnPosicionDeClienteEmpresarial))
            .ToListAsync(cancellationToken);

        var empresasCreadas = 0;

        // D-P11: alguna fila de Empresas omitida por el límite. El aviso a Soporte TALVEG no sale de esa fila sino del
        // guardado, uno por comando, igual que en EjecutarImportacionCommand.
        // También los rechazos que ya anticipó la vista previa: esas filas no llegan aquí.
        var limiteRechazado = plan.LimiteEmpresaRechazado;
        var empresasActualizadas = 0;
        const string EmpresaOClientesAsociados = "Esta empresa o alguno de sus Clientes empresariales asociados";

        // El análisis ya junta las filas de una misma Empresa. Si aun así llegan dos, ninguna cierra lo que no cita: la otra
        // puede pedirlo, y una Relación cerrada y vuelta a pedir en la misma carga se quedaría cerrada.
        var empresasEnVariasFilas = plan.Empresas
            .Where(f => empresasPorRazonSocial.Buscar(f.RazonSocial, out _) == ResultadoBusquedaPorNombre.Unico)
            .GroupBy(f => { empresasPorRazonSocial.Buscar(f.RazonSocial, out var citada); return citada!.Id; })
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet();

        // Los Centros del plan (las filas que admitió el análisis) entre una Empresa y un Cliente también son operación viva, aunque aún no estén guardados
        // o su fila se omita después: la hoja Empresas no puede quitar la Relación que la hoja Centros da por hecha.
        var paresConCentroEnElArchivo = new HashSet<ParEmpresaCliente>();
        foreach (var centro in plan.Centros)
            if (clientesIdPorRazonSocial.Buscar(centro.RazonSocialCliente, out var idDelCliente) == ResultadoBusquedaPorNombre.Unico
                && empresasPorRazonSocial.Buscar(centro.RazonSocialEmpresa, out var empresaDelCentro) == ResultadoBusquedaPorNombre.Unico)
                paresConCentroEnElArchivo.Add(new ParEmpresaCliente(empresaDelCentro!.Id, idDelCliente));

        var fusionConCentros = !reemplazar && plan.Centros.Count > 0;
        var relacionesPedidas = new HashSet<ParEmpresaCliente>();
        var altasPendientes = new HashSet<ParEmpresaCliente>();
        foreach (var fila in plan.Empresas)
        {
            Empresa empresa;
            var busquedaEmpresa = empresasPorRazonSocial.Buscar(fila.RazonSocial, out var existente);
            if (busquedaEmpresa == ResultadoBusquedaPorNombre.Ambiguo)
            {
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Empresas", fila.Fila, fila.RazonSocial, MotivoVariasEmpresas(fila.RazonSocial)));
                continue;
            }

            if (busquedaEmpresa == ResultadoBusquedaPorNombre.Rechazado)
            {
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Empresas", fila.Fila, fila.RazonSocial, MotivosDeOmision.EmpresaConOtroCif(fila.RazonSocial)));
                continue;
            }

            var esNueva = busquedaEmpresa == ResultadoBusquedaPorNombre.NoExiste;
            if (recortaEmpresas && !esNueva && !ambito.Empresa(existente!.Id))
            {
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Empresas", fila.Fila, fila.RazonSocial, AmbitoCargaMasiva.Motivo(EmpresaOClientesAsociados)));
                continue;
            }

            var asociadosBuscados = fila.ClientesAsociados.Select(nombre =>
            {
                var busqueda = clientesIdPorRazonSocial.Buscar(nombre, out var idDelCliente);
                return (Nombre: nombre, Busqueda: busqueda, Id: idDelCliente);
            }).ToList();

            var clientesDeLaFila = asociadosBuscados
                .Where(a => a.Busqueda == ResultadoBusquedaPorNombre.Unico)
                .Select(a => a.Id)
                .ToHashSet();

            var clienteEmpresarialAusente = asociadosBuscados
                .FirstOrDefault(a => a.Busqueda == ResultadoBusquedaPorNombre.NoExiste).Nombre;

            // Una referencia ausente omite la fila entera antes de resolver homónimos o modificar Relaciones Empresariales.
            // Si el ámbito de Clientes empresariales recorta, la omisión usa el mismo motivo que una referencia fuera de él.
            if (recortaClientes && (!clientesDeLaFila.All(ambito.Cliente)
                || clienteEmpresarialAusente is not null))
            {
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Empresas", fila.Fila, fila.RazonSocial, AmbitoCargaMasiva.Motivo(EmpresaOClientesAsociados)));
                continue;
            }

            if (clienteEmpresarialAusente is not null)
            {
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Empresas", fila.Fila, fila.RazonSocial, MotivoClienteEmpresarialNoEncontrado(clienteEmpresarialAusente)));
                continue;
            }

            if (asociadosBuscados.FirstOrDefault(a => a.Busqueda == ResultadoBusquedaPorNombre.Rechazado).Nombre is { } rechazado)
            {
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Empresas", fila.Fila, fila.RazonSocial, MotivoNombreRechazado(rechazado, EmpresaOClientesAsociados)));
                continue;
            }

            var clientesAmbiguos = asociadosBuscados.Where(a => a.Busqueda == ResultadoBusquedaPorNombre.Ambiguo)
                .Select(a => a.Nombre).ToList();
            if (clientesAmbiguos.Count > 0)
            {
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Empresas", fila.Fila, fila.RazonSocial, MotivoVariosClientes(clientesAmbiguos)));
                continue;
            }

            if ((!recortaEmpresas && !esNueva && !ambito.Empresa(existente!.Id))
                || (!recortaClientes && !clientesDeLaFila.All(ambito.Cliente)))
            {
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Empresas", fila.Fila, fila.RazonSocial, AmbitoCargaMasiva.Motivo(EmpresaOClientesAsociados)));
                continue;
            }

            // Un Cliente que esta misma carga ha creado o renombrado no llevaba ese nombre al analizar, y el que tenía antes ya no
            // lo lleva nadie: en ninguno de los dos casos han cambiado los datos desde el análisis.
            if (esNueva ? !nombresAntesDeRenombrar.Contains(fila.RazonSocial)
                    : !idsDeClientesCreados.Contains(existente!.Id) && !idsDeClientesRenombrados.Contains(existente.Id))
            {
                Contrastar(fila.YaExiste, existe: !esNueva);
                if (reemplazar && !esNueva && fila.YaExiste && plan.EmpresasAlAnalizar?.GetValueOrDefault(fila.Fila) != existente!.Id)
                {
                    planDesfasado = true;
                    continue;
                }
            }

            if (esNueva)
            {
                // Mismo criterio que la hoja «Clientes».
                if (identidades!.ComprobarRazonSocial(fila.RazonSocial) is { } razonSocialOcupada)
                {
                    omitidosEnEscritura.Add(new ItemImportacionDto("Empresas", fila.Fila, fila.RazonSocial, razonSocialOcupada.Mensaje));
                    continue;
                }

                // La hoja Clientes da un CIF a este nombre y, con toda ella aplicada, nadie lo lleva: su fila no entró. Crearla
                // aquí la dejaría como Empresa propia y sin CIF.
                if (nombresDeclarados.Contains(fila.RazonSocial))
                {
                    omitidosEnEscritura.Add(new ItemImportacionDto("Empresas", fila.Fila, fila.RazonSocial,
                        ambito.MotivoSinDistinguirExistencia(EmpresaOClientesAsociados, EntidadDelAmbito.Empresa,
                            MotivosDeOmision.EmpresaDeFilaClienteSinImportar(fila.RazonSocial))));
                    continue;
                }

                // D-P11: mismo criterio que EjecutarImportacionCommand; las de esta carga cuentan sin estar guardadas.
                // Sin aviso aquí, sin candado (revisión Codex r3 de la PR #2193, MEDIO 1).
                if (await limiteEmpresaPropia.ComprobarAltaAsync(empresasCreadas, esIntento: false, cancellationToken) is { } limite)
                {
                    omitidosEnEscritura.Add(new ItemImportacionDto("Empresas", fila.Fila, fila.RazonSocial, limite.Mensaje));
                    limiteRechazado = true;
                    continue;
                }

                try
                {
                    empresa = new Empresa(fila.RazonSocial);
                    empresaRepositorio.Agregar(empresa);
                    empresasDeEstaCarga.Add(empresa.Id);
                    empresasPorRazonSocial.Agregar(fila.RazonSocial, empresa);
                    empresasCreadas++;
                    ambito.RegistrarEmpresaCreada(empresa.Id);
                    if (ambito.AvisoEmpresaCreadaFueraDeCartera(empresa.Id, fila.RazonSocial) is { } aviso)
                        advertenciasEnEscritura.Add(new ItemImportacionDto("Empresas", fila.Fila, fila.RazonSocial, aviso));
                }
                catch (ArgumentException ex)
                {
                    omitidosEnEscritura.Add(new ItemImportacionDto("Empresas", fila.Fila, fila.RazonSocial, ex.Message));
                    continue;
                }
            }
            else
            {
                empresa = existente!;
            }

            if (fusionConCentros)
                relacionesPedidas.UnionWith(clientesDeLaFila
                    .Select(idClienteEmpresarial => new ParEmpresaCliente(empresa.Id, idClienteEmpresarial)));

            var clienteIdsDeseados = clientesDeLaFila;
            var asociacionesDeLaEmpresa = asociacionesActuales.Where(ec => ec.EmpresaId == empresa.Id).ToList();
            var clienteIdsActuales = asociacionesDeLaEmpresa.Select(ec => ec.ClienteId).ToHashSet();

            // Idempotencia en dos capas, ambas necesarias: entre ejecuciones,
            // la segunda pasada recalcula "deseados.Except(actuales)" como
            // conjunto vacío (las aristas ya están vigentes) y además
            // AgregarSiNoVigenteAsync no duplica; dentro de UNA ejecución,
            // dos filas del plan que resuelvan a la misma empresa mantienen
            // coherente esta lista en memoria — y el propio repositorio
            // comprueba también su ChangeTracker, doble red para el mismo
            // índice único parcial.
            // Solo hay bajas por ausencia si la fila se leyó entera: con un Cliente citado que el análisis descartó, lo que
            // falta puede ser justo ese nombre. El aviso va siempre que se quiso reemplazar, sin mirar si había alguna
            // Relación que cerrar ni por qué se descartó el nombre: una oculta o uno de fuera del ámbito se delatarían.
            var descartados = fila.ClientesDescartados ?? [];
            var cierraPorAusencia = reemplazar && !esNueva && descartados.Count == 0 && !empresasEnVariasFilas.Contains(empresa.Id);
            if (reemplazar && !esNueva && !cierraPorAusencia)
                advertenciasEnEscritura.Add(new ItemImportacionDto("Empresas", fila.Fila, fila.RazonSocial,
                    "No se cerró ninguna asociación de esta Empresa: el archivo trae para ella " +
                    (descartados.Count == 0 ? "más de una fila. Júntalas," : $"datos que no se han asociado a ningún Cliente ({string.Join("; ", descartados)}). Revísalos,") +
                    " pon en una sola celda todos los Clientes de la Empresa y vuelve a importar para cerrar las que falten."));

            var cerradas = 0;
            if (cierraPorAusencia)
            {
                var conOperacionViva = new List<string>();
                // Una Relación con un Cliente empresarial fuera del ámbito ni se cierra ni delata su existencia: se deja intacta.
                foreach (var ec in asociacionesDeLaEmpresa)
                {
                    var idCliente = ec.ClienteId;
                    if (clienteIdsDeseados.Contains(idCliente) || !ambito.Cliente(idCliente)) continue;
                    // Una Relación que no estaba al analizar no es una que el archivo haya quitado.
                    planDesfasado |= fila.ClientesConRelacion?.Contains(idCliente) != true;
                    // La misma regla que al editar la Empresa (PD-1). Aquí no para la carga: esa Relación se queda y se avisa.
                    if (paresConCentroEnElArchivo.Contains(ec)
                        || await guardDeCierre.TieneOperacionVivaAsync(empresa.Id, idCliente, cancellationToken))
                    {
                        conOperacionViva.Add(empresasActivas.First(e => e.Id == idCliente).RazonSocial);
                        continue;
                    }

                    asociacionesActuales.Remove(ec);
                    await relacionEmpresarialRepositorio.CerrarVigenteAsync(empresa.Id, idCliente, ahora, cancellationToken);
                    cerradas++;
                }

                if (conOperacionViva.Count > 0)
                    advertenciasEnEscritura.Add(new ItemImportacionDto("Empresas", fila.Fila, fila.RazonSocial,
                        MotivosDeOmision.RelacionConOperacionViva(conOperacionViva)));
            }

            var nuevasAsociaciones = 0;
            foreach (var clienteId in clienteIdsDeseados.Except(clienteIdsActuales))
            {
                var par = new ParEmpresaCliente(empresa.Id, clienteId);
                asociacionesActuales.Add(par);
                var agregada = await relacionEmpresarialRepositorio.AgregarSiNoVigenteAsync(
                    empresa.Id, clienteId, ahora, cancellationToken: cancellationToken);
                if (fusionConCentros && agregada) altasPendientes.Add(par);
                nuevasAsociaciones++;
            }

            // Solo se cierran Relaciones que el acto ve, así que el contador no delata una oculta (Cliente empresarial fuera del ámbito).
            if (!esNueva && (nuevasAsociaciones > 0 || cerradas > 0))
                empresasActualizadas++;
        }

        var empresasIdPorRazonSocial = CatalogoPorNombre<Guid>.De(
            empresasPorRazonSocial.Entradas, e => e.Nombre, e => e.Valor.Id);
        empresasIdPorRazonSocial.EsVisible = ambito.Empresa;
        // El catálogo por Id se hace con las entradas del anterior, que no llevan los nombres rechazados.
        foreach (var nombre in empresasConOtroCif)
            empresasIdPorRazonSocial.Rechazar(nombre);

        var centrosExistentes = await centrosContext.Centros.ToListAsync(cancellationToken);
        // Centros no tiene índice único por nombre (lo vigila quien los crea, con una comprobación previa): dos del
        // mismo Cliente empresarial que solo difieren en mayúsculas dejan el nombre AMBIGUO en vez de lanzar.
        static string ClaveCentro(Guid idDelCliente, string nombre) => $"{idDelCliente:N}|{Centro.NormalizarNombre(nombre)}";
        static string ClaveDe(Centro centro) => ClaveCentro(centro.ClienteId, centro.Nombre);
        var centrosPorClienteYNombre = CatalogoPorNombre<Centro>.De(
            centrosExistentes, ClaveDe, c => c);
        centrosPorClienteYNombre.EsVisible = c => ambito.Centro(c.Id);

        var idsDeCentrosCreados = new HashSet<Guid>();
        var centrosActualizados = 0;
        const string ClienteOEmpresaDelCentro = "El Cliente empresarial o la empresa de este centro";

        // Mantener el orden de las hojas en el resultado aunque la de Centros se procese al confirmar.
        var inicioDeCentros = omitidosEnEscritura.Count;
        void PrepararCentros()
        {
            var omitidosDeCentro = new List<ItemImportacionDto>();
            foreach (var fila in plan.Centros)
            {
                // Con ámbito acotado, se resuelve cada referencia antes de consultar la siguiente o el Centro de Trabajo.
                var busquedaClienteDelCentro = clientesIdPorRazonSocial.Buscar(fila.RazonSocialCliente, out var clienteId);
                bool ClienteDelCentroEnAmbito() => ambito.Cliente(clienteId);
                if (busquedaClienteDelCentro != ResultadoBusquedaPorNombre.Unico || (recortaClientes && !ClienteDelCentroEnAmbito()))
                {
                    omitidosDeCentro.Add(new ItemImportacionDto(
                        "Centros", fila.Fila, fila.Nombre, busquedaClienteDelCentro switch
                        {
                            ResultadoBusquedaPorNombre.Ambiguo => MotivoVariosClientes([fila.RazonSocialCliente]),
                            ResultadoBusquedaPorNombre.Rechazado => MotivoNombreRechazado(fila.RazonSocialCliente, ClienteOEmpresaDelCentro),
                            ResultadoBusquedaPorNombre.NoExiste => ambito.MotivoSinDistinguirExistencia(
                                ClienteOEmpresaDelCentro, EntidadDelAmbito.Cliente,
                                MotivoClienteEmpresarialNoEncontrado(fila.RazonSocialCliente)),
                            _ => AmbitoCargaMasiva.Motivo(ClienteOEmpresaDelCentro),
                        }));
                    continue;
                }

                var busquedaEmpresaDelCentro = empresasIdPorRazonSocial.Buscar(fila.RazonSocialEmpresa, out var empresaId);
                if (busquedaEmpresaDelCentro != ResultadoBusquedaPorNombre.Unico || (recortaEmpresas && !ambito.Empresa(empresaId)))
                {
                    omitidosDeCentro.Add(new ItemImportacionDto(
                        "Centros", fila.Fila, fila.Nombre, busquedaEmpresaDelCentro switch
                        {
                            ResultadoBusquedaPorNombre.Ambiguo => MotivoVariasEmpresas(fila.RazonSocialEmpresa),
                            ResultadoBusquedaPorNombre.Rechazado => MotivosDeOmision.EmpresaConOtroCif(fila.RazonSocialEmpresa),
                            ResultadoBusquedaPorNombre.NoExiste => ambito.MotivoSinDistinguirExistencia(
                                ClienteOEmpresaDelCentro, EntidadDelAmbito.Empresa,
                                $"No se encontró la empresa \"{fila.RazonSocialEmpresa}\" (ni en el sistema ni en la hoja Empresas de este archivo)."),
                            _ => MotivoEmpresaDelCentroFueraDeAmbito(ClienteDelCentroEnAmbito(), empresaId, fila.RazonSocialEmpresa),
                        }));
                    continue;
                }

                var clave = ClaveCentro(clienteId, fila.Nombre);

                var busquedaCentro = centrosPorClienteYNombre.Buscar(clave, out var existente);
                if (busquedaCentro == ResultadoBusquedaPorNombre.Ambiguo)
                {
                    omitidosDeCentro.Add(new ItemImportacionDto(
                        "Centros", fila.Fila, fila.Nombre,
                        $"Hay varios centros llamados \"{fila.Nombre}\" en este Cliente empresarial (el nombre solo cambia en mayúsculas); la importación no puede saber cuál actualizar. Unifica o renombra los duplicados y vuelve a importar."));
                    continue;
                }

                if (busquedaCentro == ResultadoBusquedaPorNombre.Unico && existente is not null)
                {
                    if (!ambito.Centro(existente.Id))
                    {
                        omitidosDeCentro.Add(new ItemImportacionDto(
                            "Centros", fila.Fila, fila.Nombre, AmbitoCargaMasiva.Motivo("Este centro")));
                        continue;
                    }

                    if (!idsDeCentrosCreados.Contains(existente.Id)) Contrastar(fila.YaExiste, existe: true);
                    if (existente.EmpresaId != empresaId)
                    {
                        omitidosDeCentro.Add(new ItemImportacionDto(
                            "Centros", fila.Fila, fila.Nombre, MotivosDeOmision.CentroDeOtraEmpresa));
                        continue;
                    }

                    if (reemplazar && fila.YaExiste && plan.CentrosAlAnalizar?.GetValueOrDefault(fila.Fila) != existente.Id)
                    {
                        planDesfasado = true;
                        continue;
                    }

                    var codigoCentro = ResolverTexto(existente.CodigoCentro, fila.CodigoCentro, reemplazar);
                    var direccion = ResolverTexto(existente.Direccion, fila.Direccion, reemplazar);
                    var contacto = ResolverTexto(existente.Contacto, fila.Contacto, reemplazar);
                    var contratoVigenteHasta = reemplazar
                        ? fila.ContratoVigenteHasta ?? existente.ContratoVigenteHasta
                        : existente.ContratoVigenteHasta ?? fila.ContratoVigenteHasta;

                    if (codigoCentro != existente.CodigoCentro || direccion != existente.Direccion
                        || contacto != existente.Contacto || contratoVigenteHasta != existente.ContratoVigenteHasta)
                    {
                        try
                        {
                            existente.Actualizar(existente.Nombre, codigoCentro, direccion, contacto, contratoVigenteHasta);
                            centrosActualizados++;
                        }
                        catch (ArgumentException ex)
                        {
                            omitidosDeCentro.Add(new ItemImportacionDto("Centros", fila.Fila, fila.Nombre, ex.Message));
                        }
                    }

                    continue;
                }

                var clienteDelCentroEnAmbito = ClienteDelCentroEnAmbito();
                if (!clienteDelCentroEnAmbito || !ambito.Empresa(empresaId))
                {
                    omitidosDeCentro.Add(new ItemImportacionDto(
                        "Centros", fila.Fila, fila.Nombre, MotivoEmpresaDelCentroFueraDeAmbito(clienteDelCentroEnAmbito, empresaId, fila.RazonSocialEmpresa)));
                    continue;
                }

                Contrastar(fila.YaExiste, existe: false);
                try
                {
                    var centro = new Centro(
                        ViaAltaCentro.Outbound,
                        clienteId, empresaId, fila.Nombre, fila.CodigoCentro, fila.Direccion, fila.Contacto, fila.ContratoVigenteHasta);
                    centroRepositorio.Agregar(centro);
                    centrosPorClienteYNombre.Agregar(clave, centro);
                    idsDeCentrosCreados.Add(centro.Id);
                    empresasDeCentrosNuevos.UnionWith([clienteId, empresaId]);
                }
                catch (ArgumentException ex)
                {
                    omitidosDeCentro.Add(new ItemImportacionDto("Centros", fila.Fila, fila.Nombre, ex.Message));
                }
            }
            omitidosEnEscritura.InsertRange(inicioDeCentros, omitidosDeCentro);
        }

        // El aviso específico solo se da si quien carga acaba de crear la Empresa y puede citar al Cliente empresarial.
        string MotivoEmpresaDelCentroFueraDeAmbito(bool clienteDelCentroEnAmbito, Guid idDeEmpresa, string razonSocial) =>
            clienteDelCentroEnAmbito && ambito.EsEmpresaCreadaFueraDelAmbito(idDeEmpresa)
                ? AmbitoCargaMasiva.MotivoEmpresaCreadaFueraDeCartera(razonSocial)
                : AmbitoCargaMasiva.Motivo(ClienteOEmpresaDelCentro);

        // Un trabajador anonimizado (Dni null) no puede ser destino de un
        // emparejamiento por DNI: queda fuera del diccionario.
        var trabajadoresExistentes = await trabajadoresContext.Trabajadores
            .Where(t => t.Dni != null)
            .ToDictionaryAsync(t => t.Dni!, StringComparer.OrdinalIgnoreCase, cancellationToken);

        var dnisEnPapelera = await DnisEnPapelera.ObtenerAsync(
            trabajadorRepositorio, plan.Trabajadores.Select(t => t.Dni).Where(dni => !trabajadoresExistentes.ContainsKey(dni)),
            cancellationToken);

        var trabajadoresCreados = 0;
        var trabajadoresActualizados = 0;
        const string EmpresaDelTrabajador = "La empresa de este trabajador";

        foreach (var fila in plan.Trabajadores)
        {
            // C-07: un DNI en la Papelera no está en el diccionario de activos, pero el índice (TenantId, Dni) lo
            // incluye: el alta haría fallar el guardado de todo el archivo (23505). Se omite solo esta fila, y antes
            // que cualquier otra causal, como en el Importador simple.
            if (!trabajadoresExistentes.ContainsKey(fila.Dni) && dnisEnPapelera.Contains(DnisEnPapelera.Normalizar(fila.Dni)))
            {
                Contrastar(fila.YaExiste, existe: false);
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Trabajadores", fila.Fila, $"{fila.Nombre} {fila.Apellidos} ({fila.Dni})", ambito.MotivoPapelera(fila.Dni)));
                continue;
            }

            var busquedaEmpresaDelTrabajador = empresasIdPorRazonSocial.Buscar(fila.RazonSocialEmpresa, out var empresaId);
            if (recortaEmpresas && (busquedaEmpresaDelTrabajador == ResultadoBusquedaPorNombre.NoExiste
                || (busquedaEmpresaDelTrabajador == ResultadoBusquedaPorNombre.Unico && !ambito.Empresa(empresaId))))
            {
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Trabajadores", fila.Fila, $"{fila.Nombre} {fila.Apellidos} ({fila.Dni})",
                    MotivoEmpresaDelTrabajadorFueraDeAmbito(empresaId, fila.RazonSocialEmpresa)));
                continue;
            }

            if (busquedaEmpresaDelTrabajador == ResultadoBusquedaPorNombre.Rechazado)
            {
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Trabajadores", fila.Fila, $"{fila.Nombre} {fila.Apellidos} ({fila.Dni})",
                    MotivosDeOmision.EmpresaConOtroCif(fila.RazonSocialEmpresa)));
                continue;
            }

            if (busquedaEmpresaDelTrabajador == ResultadoBusquedaPorNombre.Ambiguo)
            {
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Trabajadores", fila.Fila, $"{fila.Nombre} {fila.Apellidos} ({fila.Dni})", MotivoVariasEmpresas(fila.RazonSocialEmpresa)));
                continue;
            }

            if (busquedaEmpresaDelTrabajador == ResultadoBusquedaPorNombre.NoExiste)
            {
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Trabajadores", fila.Fila, $"{fila.Nombre} {fila.Apellidos} ({fila.Dni})",
                    $"No se encontró la empresa \"{fila.RazonSocialEmpresa}\" (ni en el sistema ni en la hoja Empresas de este archivo)."));
                continue;
            }

            // Tanto al fusionar como al reemplazar, un DNI nuevo también necesita la misma Empresa empleadora.
            if (plan.EmpleadorasAlAnalizar?.TryGetValue(fila.Fila, out var empleadora) == true && empleadora != empresaId)
            {
                planDesfasado = true;
                continue;
            }

            if (trabajadoresExistentes.TryGetValue(fila.Dni, out var existente))
            {
                if (!ambito.Trabajador(existente.Id))
                {
                    omitidosEnEscritura.Add(new ItemImportacionDto(
                        "Trabajadores", fila.Fila, $"{fila.Nombre} {fila.Apellidos} ({fila.Dni})", AmbitoCargaMasiva.Motivo("Este trabajador")));
                    continue;
                }

                Contrastar(fila.YaExiste, existe: true);
                if ((existente.EmpresaId ?? existente.SubcontrataId) != empresaId)
                {
                    omitidosEnEscritura.Add(new ItemImportacionDto(
                        "Trabajadores", fila.Fila, $"{fila.Nombre} {fila.Apellidos} ({fila.Dni})", MotivosDeOmision.TrabajadorDeOtraEmpresa));
                    continue;
                }

                if (reemplazar && fila.YaExiste && plan.TrabajadoresAlAnalizar?.GetValueOrDefault(fila.Fila) != existente.Id)
                {
                    planDesfasado = true;
                    continue;
                }

                var fechaNacimiento = reemplazar
                    ? fila.FechaNacimiento ?? existente.FechaNacimiento
                    : existente.FechaNacimiento ?? fila.FechaNacimiento;
                var email = ResolverTexto(existente.Email, fila.Email, reemplazar);

                if (fechaNacimiento != existente.FechaNacimiento || email != existente.Email)
                {
                    try
                    {
                        // El teléfono y el puesto no están en esta plantilla: se conservan los que tenga.
                        existente.Actualizar(existente.Nombre, existente.Apellidos, fechaNacimiento, email, existente.Observaciones,
                            existente.Alias, existente.Telefono, existente.Puesto);
                        trabajadoresActualizados++;
                    }
                    catch (ArgumentException ex)
                    {
                        omitidosEnEscritura.Add(new ItemImportacionDto(
                            "Trabajadores", fila.Fila, $"{fila.Nombre} {fila.Apellidos} ({fila.Dni})", ex.Message));
                    }
                }

                continue;
            }

            if (!ambito.Empresa(empresaId))
            {
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Trabajadores", fila.Fila, $"{fila.Nombre} {fila.Apellidos} ({fila.Dni})",
                    MotivoEmpresaDelTrabajadorFueraDeAmbito(empresaId, fila.RazonSocialEmpresa)));
                continue;
            }

            Contrastar(fila.YaExiste, existe: false);
            try
            {
                var trabajador = Trabajador.DeEmpresa(empresaId, fila.Nombre, fila.Apellidos, fila.Dni, fila.FechaNacimiento, fila.Email);
                trabajadorRepositorio.Agregar(trabajador);
                ambito.RegistrarTrabajadorCreado(trabajador.Id);
                trabajadoresExistentes[fila.Dni] = trabajador;
                trabajadoresCreados++;
            }
            catch (ArgumentException ex)
            {
                omitidosEnEscritura.Add(new ItemImportacionDto(
                    "Trabajadores", fila.Fila, $"{fila.Nombre} {fila.Apellidos} ({fila.Dni})", ex.Message));
            }
        }

        string MotivoEmpresaDelTrabajadorFueraDeAmbito(Guid idDeEmpresa, string razonSocial) =>
            ambito.EsEmpresaCreadaFueraDelAmbito(idDeEmpresa)
                ? AmbitoCargaMasiva.MotivoEmpresaCreadaFueraDeCartera(razonSocial)
                : AmbitoCargaMasiva.Motivo(EmpresaDelTrabajador);

        if (planDesfasado)
        {
            operacionImportacionRepositorio.DescartarPendientes();
            return Result.Fallo<ResultadoImportacionCombinadaDto>(ErroresCargaMasiva.DatosCambiadosDesdeElAnalisis);
        }

        // Guarda TODO lo pendiente junto con la marca de la operación en un único SaveChangesAsync: si dos
        // confirmaciones de la MISMA operación compiten, la perdedora choca en el índice único y no escribe nada.
        // D-P11: con Empresas propias nuevas, el guardado va bajo el candado de Empresa propia del Tenant y repite el
        // recuento que decide contra lo que otra operación haya confirmado desde el de cada fila, que va sin candado.
        // También con filas omitidas por el límite: su aviso sale de ahí, solo si esta confirmación guarda la marca.
        // El catálogo se leyó antes de esperar para detectar conflictos. Como en CrearCentroCommand,
        // cada alta se fecha dentro del candado que también toma el cierre mensual.
        if (empresasCreadas == 0 && !limiteRechazado && plan.Centros.Count == 0)
        {
            if (!await operacionImportacionRepositorio.GuardarSiOperacionNuevaAsync(cancellationToken))
            {
                operacionYaEjecutada = true;
                return ResultadoImportacionCombinadaDto.YaEjecutada();
            }
        }
        else
        {
            var guardado = await limiteEmpresaPropia.SerializarAsync(async ct =>
            {
                // Bajo el candado, la marca va antes que el límite: la segunda de dos confirmaciones de la MISMA
                // operación espera a que la primera confirme y ve su marca, en vez de contar la Empresa propia que esa
                // acaba de guardar y responder con el error de límite y una alerta de rechazo (revisión Codex r2 de la
                // PR #2193, MEDIO 1).
                if (!await operacionImportacionRepositorio.ExisteAsync(plan.OperacionId, ct))
                {
                    PrepararCentros();
                    if (planDesfasado)
                    {
                        operacionImportacionRepositorio.DescartarPendientes();
                        return Result.Fallo(ErroresCargaMasiva.DatosCambiadosDesdeElAnalisis);
                    }

                    // Lo que cada fila dio por dentro del ámbito se decidió antes de esperar este candado: se invalida el
                    // alcance y se relee aquí. Si algo quedó fuera, no se escribe nada (issue #2118).
                    invalidadorAlcance?.Invalidar();
                    if (!await ambito.SigueDentroBajoElCandadoAsync(alcanceDatos, ct))
                        return Result.Fallo(ErroresCargaMasiva.AmbitoCambiadoAlConfirmar);
                    var yaExistentes = empresasDeCentrosNuevos.Except(empresasDeEstaCarga).ToList();
                    if (yaExistentes.Count > 0
                        && await empresasContext.Empresas.CountAsync(e => yaExistentes.Contains(e.Id), ct) != yaExistentes.Count)
                        return Result.Fallo(ErroresCargaMasiva.EmpresaDadaDeBajaAlConfirmar);
                    if (idsDeCentrosCreados.Count > 0)
                    {
                        // «Fusionar» leyó antes del candado. «Reemplazar» pudo cerrar una Relación Empresarial
                        // solicitada que se dio por vigente. Las altas pendientes aún no se ven en la base.
                        relacionesPedidas.ExceptWith(altasPendientes);
                        if (relacionesPedidas.Count > 0 && !await SiguenVigentesAsync(relacionesPedidas, ct))
                        {
                            operacionImportacionRepositorio.DescartarPendientes();
                            return Result.Fallo(ErroresCargaMasiva.RelacionCerradaAlConfirmar);
                        }

                        // Que el Centro no existía se decidió antes de esperar, y ningún índice único lo respalda.
                        var clavesNuevas = centrosPorClienteYNombre.Entradas.Select(e => e.Valor)
                            .Where(c => idsDeCentrosCreados.Contains(c.Id)).Select(ClaveDe).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var centrosDeAhora = await centrosContext.Centros.AsNoTracking().ToListAsync(ct);
                        if (centrosDeAhora.Any(c => clavesNuevas.Contains(ClaveDe(c))))
                            return Result.Fallo(ErroresCargaMasiva.CentroCreadoAlConfirmar);
                        await requisitosMinimos.AgregarAsync(idsDeCentrosCreados, ct);
                    }
                    if (await limiteEmpresaPropia.ComprobarGuardadoAsync(empresasCreadas, ct) is { } limite)
                        return Result.Fallo(limite);
                    if (await operacionImportacionRepositorio.GuardarSiOperacionNuevaAsync(ct))
                    {
                        // Revisión Codex r3 de la PR #2193, MEDIO 1: el aviso de las filas omitidas por el límite, después
                        // de guardar la marca, para que la segunda de dos confirmaciones de la misma operación no avise
                        // de un rechazo falso. Recuento solo para el aviso, como en EjecutarImportacionCommand.
                        if (limiteRechazado)
                            _ = await limiteEmpresaPropia.ComprobarAltaAsync(empresasCreadas, esIntento: true, ct);
                        return Result.Exito();
                    }
                }
                // Fallo para que la transacción del candado se deshaga; abajo se traduce a «ya ejecutada».
                operacionYaEjecutada = true;
                return Result.Fallo(ErrorYaEjecutada);
            }, cancellationToken);
            if (operacionYaEjecutada)
                return ResultadoImportacionCombinadaDto.YaEjecutada();
            if (guardado.EsFallido)
                return Result.Fallo<ResultadoImportacionCombinadaDto>(guardado.Error);
        }

        return new ResultadoImportacionCombinadaDto(
            clientesCreados, clientesActualizados, empresasCreadas, empresasActualizadas,
            idsDeCentrosCreados.Count, centrosActualizados, trabajadoresCreados, trabajadoresActualizados,
            [.. plan.Advertencias, .. advertenciasEnEscritura], [.. plan.Omitidos, .. omitidosEnEscritura]);
    }

    private static string MotivoClienteEmpresarialNoEncontrado(string razonSocial) =>
        $"No se encontró el Cliente \"{razonSocial}\" (ni en el sistema ni en la hoja Clientes de este archivo).";

    private static string MotivoClienteConCifPropio(string razonSocial) =>
        $"En la hoja Clientes de este archivo, \"{razonSocial}\" lleva el CIF de la empresa de tu organización, así que la importación no puede saber a qué Cliente se refiere esta fila. Corrige ese CIF y vuelve a importar.";

    private static string MotivoVariasEmpresas(string razonSocial) =>
        $"Hay varias empresas con la razón social \"{razonSocial}\" en el sistema (el nombre solo cambia en mayúsculas); la importación no puede saber a cuál se refiere esta fila. Unifica o renombra las empresas duplicadas y vuelve a importar.";

    private static string MotivoVariosClientes(IReadOnlyCollection<string> razonesSociales) =>
        $"Hay varios Clientes empresariales que coinciden con {string.Join(", ", razonesSociales.Select(r => $"\"{r}\""))} salvo por mayúsculas (en el sistema o entre las filas de la hoja Clientes de este archivo) y la importación no puede saber a cuál se refiere esta fila. Unifica o renombra los duplicados y vuelve a importar.";

    /// <summary>
    /// Con Reemplazar=true, el valor del archivo gana siempre que venga
    /// informado; con Reemplazar=false (fusionar), el valor existente solo
    /// se completa si estaba vacío — nunca se sobrescribe un dato ya presente.
    /// </summary>
    private static string? ResolverTexto(string? actual, string? nuevo, bool reemplazar) =>
        reemplazar
            ? (string.IsNullOrWhiteSpace(nuevo) ? actual : nuevo)
            : (string.IsNullOrWhiteSpace(actual) ? nuevo : actual);
}
