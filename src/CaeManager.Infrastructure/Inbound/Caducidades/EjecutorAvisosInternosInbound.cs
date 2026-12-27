using System.Security.Cryptography;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Inbound.Caducidades;

internal sealed record ResultadoAvisosInternosInbound(int Programados, int Entregados, int Descartados, int Fallidos)
{
    public IReadOnlyDictionary<string, int> Exclusiones { get; init; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, int> FallosPorTipo { get; init; } = new Dictionary<string, int>();
}

// La espera del Centro fallido se comparte entre programación y revalidación.
// Una lectura incompleta deja la entrega pendiente, nunca la acredita.
internal sealed class EsperaCentrosAvisos
{
    private readonly Dictionary<(Guid Tenant, Guid Centro), (int Fallos, DateTimeOffset Hasta)> _fallos = [];

    public bool EnEspera(Guid tenant, Guid centro, DateTimeOffset ahora) =>
        _fallos.TryGetValue((tenant, centro), out var fallo) && ahora < fallo.Hasta;

    public void Fallo(Guid tenant, Guid centro, DateTimeOffset ahora)
    {
        var fallos = _fallos.GetValueOrDefault((tenant, centro)).Fallos + 1;
        _fallos[(tenant, centro)] = (fallos, ahora + CaducidadesInboundHostedService.EsperaTrasFallos(fallos));
    }

    public void Exito(Guid tenant, Guid centro) => _fallos.Remove((tenant, centro));
}

/// <summary>Una pasada en el ámbito firmado de un Tenant TCE. El llamador mantiene el liderazgo y el interruptor.</summary>
internal sealed class EjecutorAvisosInternosInbound(
    IServiceScopeFactory ambitos, TimeProvider reloj, ICanalAvisosInternosInbound canal)
{
    private sealed record Reserva(int Intento, Guid[] Entregas);
    private sealed record Destino(Guid UsuarioId, CanalAvisoInbound Canal);
    private sealed record Candidato(ReglaAvisoTenantInbound Regla, DateOnly? ToleranciaHasta)
    {
        public HashSet<Guid> CentrosOrigen { get; } = [];
        public HashSet<Guid> ClientesEmpresariales { get; } = [];
    }

    private sealed class Pasada(Guid tenantId, ILogger<EjecutorAvisosInternosInbound>? registro, EsperaCentrosAvisos? espera)
    {
        private readonly HashSet<Guid> _centrosFallidos = [];
        private readonly Dictionary<string, int> _exclusiones = [];
        private readonly Dictionary<string, int> _fallos = [];
        public int Programados { get; set; }
        public int Entregados { get; set; }
        public int Descartados { get; set; }
        public int Fallidos { get; private set; }
        public Dictionary<Guid, CentroDeAvisosInbound> CentroPorHecho { get; } = [];
        public Dictionary<CentroDeAvisosInbound, List<HechoParaAvisoInbound>> Valoraciones { get; } = [];

        public bool OmitirLectura(Guid centroId, DateTimeOffset ahora) =>
            _centrosFallidos.Contains(centroId) || espera?.EnEspera(tenantId, centroId, ahora) == true;

        public void FalloCentro(Guid centroId, DateTimeOffset ahora, string fase, Exception error)
        {
            _centrosFallidos.Add(centroId);
            espera?.Fallo(tenantId, centroId, ahora);
            Fallo(fase, error);
        }

        public void CentroLeido(Guid centroId) => espera?.Exito(tenantId, centroId);

        public void Excluir(string motivo, int cantidad = 1)
        {
            if (cantidad > 0)
                _exclusiones[motivo] = _exclusiones.GetValueOrDefault(motivo) + cantidad;
        }

        public void Fallo(string fase, Exception? error = null)
        {
            // Ni la excepción ni su mensaje son seguros para el registro.
            var tipo = error?.GetBaseException().GetType().Name ?? "CanalCerrado";
            registro?.LogWarning("Fallo de avisos internos Inbound del Tenant propietario {TenantId} en {Fase} de tipo {Tipo}", tenantId, fase, tipo);
            _fallos[tipo] = _fallos.GetValueOrDefault(tipo) + 1;
            Fallidos++;
        }

        public ResultadoAvisosInternosInbound Resultado() => new(Programados, Entregados, Descartados, Fallidos)
        {
            Exclusiones = _exclusiones,
            FallosPorTipo = _fallos,
        };
    }

    private enum Resultado { Entregado, Descartado, CanalCerrado, SinReserva, LecturaIncompleta }

    public async Task<ResultadoAvisosInternosInbound> EjecutarAsync(Func<bool> habilitado,
        CancellationToken cancellationToken, int limite = 50, EsperaCentrosAvisos? espera = null)
    {
        if (limite is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(limite));
        if (AmbitoActorAuditoria.TipoActorActual != TipoActor.Sistema
            || AmbitoTenantExplicito.TenantIdActual is not { } tenantId || tenantId == Guid.Empty)
            throw new InvalidOperationException("La pasada requiere el Actor Sistema y el Tenant TCE explícito.");
        if (!habilitado())
            return new(0, 0, 0, 0);

        await using var raiz = ambitos.CreateAsyncScope();
        var pasada = new Pasada(tenantId, raiz.ServiceProvider.GetService<ILogger<EjecutorAvisosInternosInbound>>(), espera);
        await EjecutarFaseAsync("Programación", ct => ProgramarAsync(tenantId, limite, habilitado, pasada, ct));
        if (habilitado())
            await EjecutarFaseAsync("Entrega", ct => EntregarPendientesAsync(tenantId, limite, habilitado, pasada, ct));
        return pasada.Resultado();

        async Task EjecutarFaseAsync(string fase, Func<CancellationToken, Task> ejecutar)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(10), reloj);
            using var enlace = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, plazo.Token);
            try
            {
                await ejecutar(enlace.Token);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                pasada.Fallo(fase, ex);
            }
        }
    }

    private async Task EntregarPendientesAsync(Guid tenantId, int limite, Func<bool> habilitado,
        Pasada pasada, CancellationToken ct)
    {
        IReadOnlyList<Guid> pendientes;
        await using (var lectura = ambitos.CreateAsyncScope())
        {
            var db = lectura.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            pendientes = await new AvisosInboundRepository(db).ListarPendientesAsync(
                DiaDeNegocio.Hoy(reloj), await InstanteReservaAsync(db, ct), limite, ct);
        }

        var hoy = DiaDeNegocio.Hoy(reloj);
        var intentados = 0;
        foreach (var id in pendientes)
        {
            ct.ThrowIfCancellationRequested();
            if (intentados >= limite || !habilitado() || hoy != DiaDeNegocio.Hoy(reloj))
                break;
            Reserva? reserva;
            try
            {
                reserva = await EnTransaccionAsync(db => ReservarAsync(db, id, habilitado, intentados, limite, pasada, ct), ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                continue;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                pasada.Fallo("Reserva", ex);
                continue;
            }

            if (reserva is null)
                continue;
            if (reserva.Entregas.Length == 0)
            {
                pasada.Descartados++;
                pasada.Excluir(nameof(MotivoDescarteAvisoInbound.SinDestinatarios));
            }
            foreach (var entregaId in reserva.Entregas)
            {
                ct.ThrowIfCancellationRequested();
                if (intentados >= limite || !habilitado() || hoy != DiaDeNegocio.Hoy(reloj))
                    break;
                intentados++;
                try
                {
                    var resultado = await EntregarAsync(tenantId, id, entregaId, reserva.Intento, habilitado, pasada, ct);
                    if (resultado == Resultado.SinReserva)
                        break;
                    if (resultado == Resultado.Entregado)
                        pasada.Entregados++;
                    else if (resultado == Resultado.Descartado)
                        pasada.Descartados++;
                    else if (resultado == Resultado.CanalCerrado)
                        pasada.Fallo("Canal");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    pasada.Fallo("Entrega individual", ex);
                }
            }
        }
    }

    // Los reintentos de EF solo abarcan escrituras en la base. Cada intento usa un contexto limpio.
    // Como en DespachadorBandejaSalida, la reserva se confirma antes de contactar con el canal.
    // Cada reintento necesita un ámbito y un contexto nuevos. ITransaccionDeComando reutiliza el
    // contexto del comando. Solo escribimos la programación y las entregas, sin entradas del cálculo.
    private async Task<T> EnTransaccionAsync<T>(Func<CaeManagerDbContext, Task<T>> accion, CancellationToken ct)
    {
        await using var raiz = ambitos.CreateAsyncScope();
        var estrategia = raiz.ServiceProvider.GetRequiredService<CaeManagerDbContext>().Database.CreateExecutionStrategy();
        return await estrategia.ExecuteAsync(async token =>
        {
            await using var ambito = ambitos.CreateAsyncScope();
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            await using var transaccion = await db.Database.BeginTransactionAsync(token);
            var resultado = await accion(db);
            await transaccion.CommitAsync(token);
            return resultado;
        }, ct);
    }

    private async Task ProgramarAsync(Guid tenantId, int limite, Func<bool> habilitado, Pasada pasada,
        CancellationToken ct)
    {
        await using var lectura = ambitos.CreateAsyncScope();
        var db = lectura.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var ahora = reloj.GetUtcNow();
        var hoy = DiaDeNegocio.De(ahora);
        if (!await LineaVigenteAsync(db, tenantId, ct) || !habilitado())
            return;
        // El inicio tiene que sobrevivir también a un fallo al materializar la serie.
        var grupo = await EnTransaccionAsync(datos => new AvisosInboundRepository(datos).IniciarPasadaAsync(hoy, ct), ct);
        if (!habilitado())
            return;
        await new AvisosInboundRepository(db).CompletarSerieAsync(hoy, habilitado, ct);
        if (!habilitado())
            return;
        var reglas = await ReglasAsync(db, hoy, ct);
        if (reglas.Count == 0)
            return;

        // La huella reabre el día. Solo el historial de C-1 fecha la activación, incluso si cambiaron reglas.
        var ajuste = CambioConfiguracionInbound.CodigoDe(CadenaInbound.DocumentoCaducado);
        var activa = reglas.Values.Any(r => r.Disparador == DisparadorAvisoInbound.Vencimiento)
            ? await db.ConfiguracionesInboundTenant
                .Where(c => c.TenantId == tenantId && c.ModoDocumentoCaducado == ModoCadena.Activa)
                .Select(c => new
                {
                    Ultima = c.Historial.Where(h => h.Ajuste == ajuste && h.ValorNuevo == nameof(ModoCadena.Activa))
                        .OrderByDescending(h => h.VersionNueva)
                        .Select(h => new { h.VersionNueva, h.CambiadoEnUtc }).FirstOrDefault()
                }).SingleOrDefaultAsync(ct)
            : null;
        var activas = activa is not null;
        // Sin historial se conserva la ventana de recuperación completa.
        // Si C-1 se activa después de la última pasada del día, la activación cuenta desde ese mismo día.
        DateOnly? inicioActivacion = activa?.Ultima?.CambiadoEnUtc is { } instante ? DiaDeNegocio.De(instante) : null;
        var versiones = string.Join(",", reglas.Values.OrderBy(r => r.Id)
            .Select(r => FormattableString.Invariant($"{r.Id:N}/{r.RevisionProgramacion}")));
        static string Huella(string valor) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(valor)));
        // Dos activaciones pueden tener la misma fecha y no haber ninguna pasada mientras C-1 está apagada.
        var marca = activa?.Ultima is { } ultima ? FormattableString.Invariant($"/C-1/{ultima.VersionNueva}") : "/C-1";
        var huella = Huella(activas ? versiones + marca : versiones);
        if (grupo.UltimaPasadaCompletada >= hoy && grupo.HuellaReglasCompletadas == huella)
            return;
        var desde = grupo.UltimaPasadaCompletada ?? grupo.PrimeraPasadaIntentada!.Value;
        var anteriores = db.AvisosProgramados.AsNoTracking().Where(a => a.GrupoDestinoId == grupo.Id && a.DiaPrevisto <= hoy);
        var anulados = anteriores.Where(a => a.MotivoDescarte == MotivoDescarteAvisoInbound.RevisionCambiada);
        var validos = anteriores.Where(a => a.MotivoDescarte != MotivoDescarteAvisoInbound.RevisionCambiada);
        var idsActivos = reglas.Keys.ToArray();
        // Fuera de la ventana normal solo se recupera una clave invalidada que aún no tiene reemplazo.
        var recuperar = (await anulados.Where(a => idsActivos.Contains(a.ReglaId)
                && (a.DiaPrevisto >= desde || grupo.HuellaReglasCompletadas != huella)
                && !validos.Any(v => v.ReglaId == a.ReglaId && v.HechoId == a.HechoId && v.DiaPrevisto == a.DiaPrevisto))
            .Select(a => new ClaveAvisoInbound(a.GrupoDestinoId, a.ReglaId, a.HechoId, a.DiaPrevisto))
            .ToListAsync(ct)).ToHashSet();
        var inicio = recuperar.Select(c => c.DiaPrevisto).Append(desde).Min();
        var existentes = (await validos.Where(a => a.DiaPrevisto >= desde)
            .Select(a => new ClaveAvisoInbound(a.GrupoDestinoId, a.ReglaId, a.HechoId, a.DiaPrevisto))
            .ToListAsync(ct)).ToHashSet();
        var motor = reglas.Values.Select(r => r.ParaMotor()).ToArray();
        pasada.Excluir("PendienteDeSubirSinFecha", motor.Count(r => r.Pauta.Estados.Contains(EstadoParaAvisoInbound.PendienteDeSubir)));
        var cuentas = await DirectorioUsuariosTenant.DestinatariosInboundAsync(db, tenantId, ahora, null, ct);
        var resumenes = new Dictionary<ClaveAvisoInbound, Candidato>();
        var noLeidos = new List<CentroDeAvisosInbound>();
        var intentos = 0;
        foreach (var centro in await HechosAvisosInbound.CentrosAsync(db, hoy, ct))
        {
            if (!PuedeContinuar())
                return;
            if (!motor.Any(r => r.AplicaEl(centro.CentroId, hoy)))
                continue;
            if (pasada.OmitirLectura(centro.CentroId, reloj.GetUtcNow()))
            {
                noLeidos.Add(centro);
                continue;
            }
            try
            {
                await using var ambito = ambitos.CreateAsyncScope();
                var datos = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
                var hechos = await HechosAvisosInbound.LeerAsync(datos, centro, ahora.UtcDateTime, ct,
                    cantidad => pasada.Excluir("ParticipacionAmbigua", cantidad),
                    cantidad => pasada.Excluir("DocumentoSinTipo", cantidad),
                    cantidad => pasada.Excluir("DocumentoSinFechaDeTipo", cantidad));
                foreach (var hecho in hechos)
                {
                    ct.ThrowIfCancellationRequested();
                    pasada.CentroPorHecho[hecho.HechoId] = centro;
                    foreach (var aviso in AvisosInternosInbound.Evaluar(hoy, inicio, grupo.Id, motor, hecho, activas))
                    {
                        var clave = aviso.Clave;
                        if (clave.DiaPrevisto < inicioActivacion
                            && reglas[clave.ReglaId].Disparador == DisparadorAvisoInbound.Vencimiento)
                            continue;
                        if (existentes.Contains(clave) || (clave.DiaPrevisto < desde && !recuperar.Contains(clave)))
                            continue;
                        if (!resumenes.TryGetValue(clave, out var candidato))
                            candidato = new(reglas[clave.ReglaId], aviso.ToleranciaHasta);
                        candidato.CentrosOrigen.Add(centro.CentroId);
                        candidato.ClientesEmpresariales.Add(centro.ClienteEmpresarialId);
                        if (clave.HechoId is null)
                            resumenes[clave] = candidato;
                        else
                        {
                            if (!PuedeContinuar())
                                return;
                            await GuardarAsync(clave, candidato);
                        }
                    }
                }
                pasada.CentroLeido(centro.CentroId);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                pasada.FalloCentro(centro.CentroId, reloj.GetUtcNow(), "Centro de Trabajo", ex);
                noLeidos.Add(centro);
            }
        }

        // Se avisa por los Centros leídos y se registra el resumen incompleto. El fallo
        // deja abierta la pasada para recuperar avisos individuales.
        if (noLeidos.Count > 0)
            pasada.Excluir("ResumenIncompleto", resumenes.Count);
        foreach (var (clave, candidato) in resumenes)
        {
            if (!PuedeContinuar())
                return;
            // La clave del resumen se sella una sola vez. Una lectura fallida no demuestra
            // que falte un hecho. Solo la revalidación previa al envío puede acreditarlo.
            var aplicable = candidato.Regla.ParaMotor();
            foreach (var centro in noLeidos.Where(c => aplicable.AplicaEl(c.CentroId, clave.DiaPrevisto)))
            {
                candidato.CentrosOrigen.Add(centro.CentroId);
                candidato.ClientesEmpresariales.Add(centro.ClienteEmpresarialId);
            }
            await GuardarAsync(clave, candidato);
        }

        if (noLeidos.Count == 0 && pasada.Fallidos == 0 && PuedeContinuar())
        {
            await EnTransaccionAsync(async datos =>
            {
                var actual = await new AvisosInboundRepository(datos).ObtenerGrupoInternoAsync(ct);
                if (actual is not null && actual.UltimaPasadaCompletada == grupo.UltimaPasadaCompletada
                    && actual.HuellaReglasCompletadas == grupo.HuellaReglasCompletadas)
                    actual.CompletarPasada(hoy, huella);
                try
                {
                    return await datos.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    // Otra instancia puede haber cerrado la misma pasada entre la lectura y la escritura.
                    if (!await db.GruposDestinoAvisoInbound.AsNoTracking().AnyAsync(g => g.Id == grupo.Id
                        && g.UltimaPasadaCompletada == hoy && g.HuellaReglasCompletadas == huella, ct))
                        throw;
                    return 0;
                }
            }, ct);
        }

        bool PuedeContinuar() => intentos < limite && habilitado() && hoy == DiaDeNegocio.Hoy(reloj);

        async Task GuardarAsync(ClaveAvisoInbound clave, Candidato candidato)
        {
            var regla = candidato.Regla;
            var destinos = new HashSet<Destino>();
            var hayCartera = false;
            foreach (var cuenta in cuentas)
            {
                if (cuenta.ClienteEmpresarialId is { } clienteEmpresarialId && !candidato.ClientesEmpresariales.Contains(clienteEmpresarialId))
                    continue;
                hayCartera = true;
                if (regla.PorCorreo && !string.IsNullOrWhiteSpace(cuenta.Correo))
                    destinos.Add(new(cuenta.UsuarioId, CanalAvisoInbound.Correo));
                if (regla.AlIniciarSesion)
                    destinos.Add(new(cuenta.UsuarioId, CanalAvisoInbound.InicioSesion));
            }
            try
            {
                if (recuperar.Contains(clave))
                {
                    // Una reserva parcial puede haber confirmado ya un canal del mismo Gestor CAE.
                    var confirmados = await anulados.Where(a => a.ReglaId == clave.ReglaId
                            && a.HechoId == clave.HechoId && a.DiaPrevisto == clave.DiaPrevisto)
                        .SelectMany(a => a.Entregas).Where(e => e.Estado == EstadoEntregaAvisoInbound.Entregado)
                        .Select(e => new Destino(e.UsuarioId, e.Canal)).ToListAsync(ct);
                    destinos.ExceptWith(confirmados);
                    if (destinos.Count == 0 && confirmados.Count > 0)
                    {
                        existentes.Add(clave);
                        return;
                    }
                }
                intentos++;
                // El bloqueo compartido con las ediciones de regla dura solo hasta el commit de esta alta.
                var creado = await EnTransaccionAsync(async datos =>
                {
                    var aviso = AvisoProgramadoInbound.Programar(grupo.Id, regla,
                        clave.HechoId, clave.DiaPrevisto, candidato.ToleranciaHasta, candidato.CentrosOrigen);
                    foreach (var destino in destinos)
                        aviso.AgregarEntrega(regla, destino.UsuarioId, destino.Canal);
                    var guardado = await new AvisosInboundRepository(datos).ObtenerOCrearAvisoAsync(aviso, ct);
                    if (guardado.Id != aviso.Id)
                        return false;
                    if (destinos.Count == 0)
                    {
                        guardado.DescartarSinDestinatarios();
                        await datos.SaveChangesAsync(ct);
                    }
                    return true;
                }, ct);
                existentes.Add(clave);
                if (!creado)
                    return;
                pasada.Programados++;
                if (destinos.Count == 0)
                {
                    pasada.Descartados++;
                    pasada.Excluir(hayCartera ? "SinCorreoConfirmado" : "SinCartera");
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                pasada.Fallo("Alta de aviso", ex);
            }
        }
    }

    // PostgreSQL contrasta las reservas con statement_timestamp(). El calendario de negocio sigue el TimeProvider.
    private static Task<DateTime> InstanteReservaAsync(CaeManagerDbContext db, CancellationToken ct) =>
        db.Database.SqlQuery<DateTime>($"SELECT statement_timestamp() AS \"Value\"").SingleAsync(ct);

    private async Task<Reserva?> ReservarAsync(CaeManagerDbContext db, Guid id, Func<bool> habilitado,
        int intentados, int limite, Pasada pasada, CancellationToken ct)
    {
        var aviso = await new AvisosInboundRepository(db).ObtenerAvisoAsync(id, ct);
        if (aviso is null)
            return null;
        // Sin Centro de Trabajo conocido, la espera solo se comprueba al revalidar tras la reserva.
        if (aviso.HechoId is { } hechoId && pasada.CentroPorHecho.TryGetValue(hechoId, out var centro)
            && pasada.OmitirLectura(centro.CentroId, reloj.GetUtcNow()))
            return null;
        var ahora = await InstanteReservaAsync(db, ct);
        if (aviso.Estado == EstadoEntregaAvisoInbound.EnCurso
            && ahora - aviso.ReservadoEnUtc >= AvisoProgramadoInbound.LimiteReserva)
        {
            aviso.LiberarTrasFallo(ahora);
            await db.SaveChangesAsync(ct);
        }
        if (aviso.Estado != EstadoEntregaAvisoInbound.Pendiente)
            return null;
        var entregas = aviso.Entregas.Where(e => e.Estado == EstadoEntregaAvisoInbound.Pendiente)
            .Select(e => e.Id).Order().ToArray();
        if (entregas.Length == 0)
        {
            aviso.DescartarSinDestinatarios();
            await db.SaveChangesAsync(ct);
            return new(0, []);
        }
        // Evitar partir un aviso por el trabajo ya realizado. PostgreSQL solo admite liberar
        // una reserva en curso cuando ha vencido, incluso si se apaga el interruptor.
        if (!habilitado() || (intentados > 0 && entregas.Length > limite - intentados))
            return null;
        var intento = aviso.Reservar(ahora);
        await db.SaveChangesAsync(ct);
        // Con una cota pequeña, un primer destinatario que siempre falla no debe monopolizar cada reserva.
        var inicio = (intento - 1) % entregas.Length;
        return new(intento, [.. entregas.Skip(inicio), .. entregas.Take(inicio)]);
    }

    private async Task<Resultado> EntregarAsync(Guid tenantId, Guid id, Guid entregaId, int intento,
        Func<bool> habilitado, Pasada pasada, CancellationToken ct)
    {
        await using var ambito = ambitos.CreateAsyncScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var repositorio = new AvisosInboundRepository(db);
        var aviso = await db.AvisosProgramados.AsNoTracking().Include(a => a.Entregas.Where(e => e.Id == entregaId))
            .SingleOrDefaultAsync(a => a.Id == id && a.TenantId == tenantId, ct);
        if (aviso is null || !Vigente(aviso, intento, entregaId, await InstanteReservaAsync(db, ct)))
            return Resultado.SinReserva;
        var entrega = aviso.Entregas.Single();
        var hoy = DiaDeNegocio.Hoy(reloj);
        var reglas = await ReglasAsync(db, hoy, ct);
        if (!reglas.TryGetValue(aviso.ReglaId, out var regla) || regla.RevisionProgramacion != aviso.RevisionProgramada)
            return Resultado.SinReserva;

        var clave = new ClaveAvisoInbound(aviso.GrupoDestinoId, aviso.ReglaId, aviso.HechoId, aviso.DiaPrevisto);
        MotivoDescarteAvisoInbound? motivo = null;
        string? correo = null;
        if (!await LineaVigenteAsync(db, tenantId, ct))
            motivo = MotivoDescarteAvisoInbound.CanalNoVigente;
        else
        {
            var destino = await RevalidarAsync(db, tenantId, hoy, clave, aviso,
                entrega, regla, reglas.Values.Select(r => r.ParaMotor()).ToArray(), pasada, ct);
            if (destino is null)
                return Resultado.LecturaIncompleta;
            (motivo, correo) = destino.Value;
        }

        if (!await LineaVigenteAsync(db, tenantId, ct)
            || (regla.Disparador == DisparadorAvisoInbound.Vencimiento
                && !await AvisosInboundRepository.CaducidadesActivasAsync(db, tenantId, ct)))
            motivo = MotivoDescarteAvisoInbound.CanalNoVigente;
        var corte = await InstanteReservaAsync(db, ct) - AvisoProgramadoInbound.LimiteReserva;
        var vigente = await db.AvisosProgramados.AnyAsync(a => a.Id == id && a.Intentos == intento
            && a.Estado == EstadoEntregaAvisoInbound.EnCurso && a.ReservadoEnUtc > corte
            && a.Entregas.Any(e => e.Id == entregaId && e.Estado == EstadoEntregaAvisoInbound.Pendiente)
            && db.ReglasAvisoInbound.Any(r => r.Id == a.ReglaId && r.Activa && !r.Retirada && r.RevisionProgramacion == a.RevisionProgramada), ct);
        if (!vigente || hoy != DiaDeNegocio.Hoy(reloj) || !habilitado())
            return Resultado.SinReserva;

        if (motivo is null)
        {
            ct.ThrowIfCancellationRequested();
            if (!await canal.EntregarAsync(entrega.Id, entrega.UsuarioId, entrega.Canal, correo, ct))
                return Resultado.CanalCerrado;
        }

        // La entrega es al menos una vez. Si cambia la revisión de programación tras la aceptación,
        // el disparador descarta la entrega pendiente y no permite confirmarla. Al recuperar la clave
        // solo se excluyen entregas confirmadas, por lo que el canal puede recibir el aviso otra vez.
        // Una vez aceptado por el canal, el apagado y el plazo de entrega no deben cortar la confirmación.
        using var plazo = new CancellationTokenSource(TimeSpan.FromSeconds(30), reloj);
        var confirmar = motivo is null ? plazo.Token : ct;
        var confirmado = await repositorio.ObtenerAvisoAsync(id, confirmar);
        var ahora = await InstanteReservaAsync(db, confirmar);
        if (confirmado is null || !Vigente(confirmado, intento, entregaId, ahora))
            return Resultado.SinReserva;
        if (motivo is { } descarte)
            confirmado.DescartarEntrega(entregaId, intento, ahora, descarte);
        else
            confirmado.ConfirmarEntrega(entregaId, intento, ahora);
        try
        {
            await db.SaveChangesAsync(confirmar);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Resultado.SinReserva;
        }
        if (motivo is null)
            return Resultado.Entregado;
        pasada.Excluir(motivo.Value.ToString());
        return Resultado.Descartado;
    }

    private async Task<(MotivoDescarteAvisoInbound? Motivo, string? Correo)> RevalidarDestinoAsync(
        CaeManagerDbContext db, Guid tenantId, EntregaAvisoInbound entrega, Candidato candidato, CancellationToken ct)
    {
        var cuentas = await DirectorioUsuariosTenant.DestinatariosInboundAsync(db, tenantId, reloj.GetUtcNow(), entrega.UsuarioId, ct);
        var cuenta = cuentas.FirstOrDefault(c => c.ClienteEmpresarialId is null
            || candidato.ClientesEmpresariales.Contains(c.ClienteEmpresarialId.Value));
        if (cuenta is null)
            return (MotivoDescarteAvisoInbound.DestinatarioNoVigente, null);
        if (entrega.Canal == CanalAvisoInbound.Correo && candidato.Regla.PorCorreo && !string.IsNullOrWhiteSpace(cuenta.Correo))
            return (null, cuenta.Correo);
        if (entrega.Canal == CanalAvisoInbound.InicioSesion && candidato.Regla.AlIniciarSesion)
            return (null, null);
        return (MotivoDescarteAvisoInbound.CanalNoVigente, null);
    }

    private static bool Vigente(AvisoProgramadoInbound aviso, int intento, Guid entregaId, DateTime ahora) =>
        aviso is { Estado: EstadoEntregaAvisoInbound.EnCurso, ReservadoEnUtc: { } inicio }
        && aviso.Intentos == intento && ahora - inicio < AvisoProgramadoInbound.LimiteReserva
        && aviso.Entregas.Any(e => e.Id == entregaId && e.Estado == EstadoEntregaAvisoInbound.Pendiente);

    private Task<bool> LineaVigenteAsync(CaeManagerDbContext db, Guid tenantId, CancellationToken ct) =>
        LineaInboundVigenteQueryHandler.TieneLineaVigenteAsync(db, tenantId, reloj.GetUtcNow().UtcDateTime, ct);

    private static Task<Dictionary<Guid, ReglaAvisoTenantInbound>> ReglasAsync(
        CaeManagerDbContext db, DateOnly hoy, CancellationToken ct) =>
        db.ReglasAvisoInbound.AsNoTracking().Include(r => r.Centros)
            .Where(r => r.Activa && !r.Retirada && r.ActivaDesde <= hoy).ToDictionaryAsync(r => r.Id, ct);

    // La valoración de esta tanda solo sirve para localizar Centros candidatos. Antes de entregar
    // se vuelve a leer el Centro que acredita el hecho y se comprueba de nuevo la Asignación de Cartera.
    private async Task<(MotivoDescarteAvisoInbound? Motivo, string? Correo)?> RevalidarAsync(
        CaeManagerDbContext db, Guid tenantId, DateOnly hoy, ClaveAvisoInbound clave, AvisoProgramadoInbound aviso,
        EntregaAvisoInbound entrega, ReglaAvisoTenantInbound regla, ReglaAvisoInbound[] motor,
        Pasada pasada, CancellationToken ct)
    {
        // Al cabo de una semana el motor solo puede acreditar una ocurrencia posterior.
        if (regla.Disparador == DisparadorAvisoInbound.ResumenPeriodico && hoy.DayNumber - clave.DiaPrevisto.DayNumber >= 7)
            return (MotivoDescarteAvisoInbound.HechoNoVigente, null);

        var cuentas = await DirectorioUsuariosTenant.DestinatariosInboundAsync(db, tenantId, reloj.GetUtcNow(), entrega.UsuarioId, ct);
        if (cuentas.Count == 0)
            return (MotivoDescarteAvisoInbound.DestinatarioNoVigente, null);
        var activas = await AvisosInboundRepository.CaducidadesActivasAsync(db, tenantId, ct);
        var aplicable = regla.ParaMotor();
        var centros = await HechosAvisosInbound.CentrosAsync(db, hoy, ct);
        // Igual que en Inicio: un Centro ajeno a la programación no mantiene vivo el aviso de otro.
        centros.RemoveAll(c => !aviso.PuedeAcreditarlo(c.CentroId));
        if (clave.HechoId is { } id && pasada.CentroPorHecho.TryGetValue(id, out var origen))
            centros.RemoveAll(c => c != origen);
        var lecturaIncompleta = false;
        foreach (var centro in centros)
        {
            ct.ThrowIfCancellationRequested();
            if (!aplicable.AplicaEl(centro.CentroId, clave.DiaPrevisto)
                || !cuentas.Any(c => c.ClienteEmpresarialId == null || c.ClienteEmpresarialId == centro.ClienteEmpresarialId))
                continue;
            if (pasada.OmitirLectura(centro.CentroId, reloj.GetUtcNow()))
            {
                lecturaIncompleta = true;
                continue;
            }
            if (pasada.Valoraciones.TryGetValue(centro, out var previos) && !Contiene(previos))
                continue;

            List<HechoParaAvisoInbound> hechos;
            try
            {
                await using var lectura = ambitos.CreateAsyncScope();
                var datos = lectura.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
                hechos = await HechosAvisosInbound.LeerAsync(datos, centro, reloj.GetUtcNow().UtcDateTime, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                pasada.FalloCentro(centro.CentroId, reloj.GetUtcNow(), "Revalidación de Centro de Trabajo", ex);
                lecturaIncompleta = true;
                continue;
            }
            pasada.CentroLeido(centro.CentroId);
            pasada.Valoraciones[centro] = hechos;
            if (!Contiene(hechos))
                continue;
            var candidato = new Candidato(regla, aviso.ToleranciaHasta);
            candidato.ClientesEmpresariales.Add(centro.ClienteEmpresarialId);
            return await RevalidarDestinoAsync(db, tenantId, entrega, candidato, ct);
        }
        if (lecturaIncompleta)
            return null;
        return (MotivoDescarteAvisoInbound.HechoNoVigente, null);

        bool Contiene(List<HechoParaAvisoInbound> hechos) =>
            AvisosInternosInbound.HechoVigente(hoy, clave, aviso.ToleranciaHasta, motor, hechos, activas) is not null;
    }
}
