using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ControlAcceso.Commands.AsignarCentrosControlAcceso;
using CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerCentrosDeControlAccesoDeUsuario;
using CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerMisCentrosDeControlAcceso;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Operaciones.IncorporacionCartera;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Usuarios;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ControlAcceso;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ControlAcceso;

/// <summary>
/// AF-01: la persona con el rol «Control de acceso» solo opera los Centros que el Gestor CAE le asignó. En otro Centro del
/// mismo Tenant recibe una lista vacía; el comando solo asigna a una cuenta activa con el rol y solo Centros del Tenant y del
/// alcance de quien asigna.
/// </summary>
public class ControlAccesoCentrosTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid Portero = Guid.NewGuid();

    private sealed class Puerta(params CapacidadInbound[] concedidas) : IAutorizacionInbound
    {
        public bool Revocada { get; set; }

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(!Revocada && concedidas.Contains(capacidad));
    }

    private sealed class Repositorio : IUsuarioControlAccesoCentroRepository
    {
        public Dictionary<Guid, string> ConSalidasPendientes { get; } = [];
        public Dictionary<Guid, (string Nombre, Guid ClienteEmpresarialId)> DeBaja { get; } = [];
        public List<Guid> CentrosBloqueados { get; } = [];
        public Action? AlBloquearVigencia { get; set; }

        public Task BloquearVigenciaDeCentrosAsync(IReadOnlyCollection<Guid> centroIds)
        {
            Llamadas.Add("bloquear vigencia");
            CentrosBloqueados.AddRange(centroIds);
            AlBloquearVigencia?.Invoke();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<Guid, (string Nombre, Guid ClienteEmpresarialId)>> CentrosDeBajaAsignadosAsync(
            IReadOnlyCollection<Guid> centrosAsignados, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, (string Nombre, Guid ClienteEmpresarialId)>>(DeBaja
                .Where(c => centrosAsignados.Contains(c.Key)).ToDictionary(c => c.Key, c => c.Value));

        public Task<IReadOnlyDictionary<Guid, string>> CentrosDeBajaConEntradasAbiertasAsync(
            IReadOnlyCollection<Guid> centrosAsignados, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(ConSalidasPendientes
                .Where(c => centrosAsignados.Contains(c.Key)).ToDictionary(c => c.Key, c => c.Value));

        public Task<bool> CentroVigenteAsync(Guid centroId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public List<UsuarioControlAccesoCentro> Filas { get; } = [];

        public List<string> Llamadas { get; } = [];
        public Action? AlTomarCandado { get; set; }

        public Task<IReadOnlyList<UsuarioControlAccesoCentro>> ObtenerDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default)
        {
            Llamadas.Add($"leer:{usuarioId}");
            return Task.FromResult<IReadOnlyList<UsuarioControlAccesoCentro>>(Filas.Where(f => f.UsuarioId == usuarioId).ToList());
        }

        public Task BloquearDeUsuarioAsync(Guid tenantId, Guid usuarioId, CancellationToken cancellationToken = default)
        {
            Llamadas.Add($"bloquear:{tenantId}:{usuarioId}");
            AlTomarCandado?.Invoke();
            return Task.CompletedTask;
        }

        public void Agregar(UsuarioControlAccesoCentro asignacion) => Filas.Add(asignacion);

        public void Retirar(UsuarioControlAccesoCentro asignacion) => Filas.Remove(asignacion);
    }

    private sealed class TransaccionConRegistro(List<string> llamadas, bool reintentar = false) : ITransaccionDeComando
    {
        public async Task<Result> EjecutarAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            var resultado = await EjecutarIntentoAsync();
            if (reintentar)
            {
                resultado.EsExitoso.Should().BeTrue("el primer intento no cambia la selección");
                return await EjecutarIntentoAsync();
            }

            return resultado;

            async Task<Result> EjecutarIntentoAsync()
            {
                llamadas.Add("abrir transacción");
                try
                {
                    return await operacion(cancellationToken);
                }
                finally
                {
                    llamadas.Add("cerrar transacción");
                }
            }
        }
    }

    private sealed class ExcepcionPostgresFalsa(string estadoSql) : DbException
    {
        public override string SqlState => estadoSql;
    }

    private sealed class Guardado(DbUpdateException? excepcion = null) : IUnitOfWork
    {
        public int Guardados { get; private set; }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            Guardados++;
            return excepcion is null ? Task.FromResult(1) : Task.FromException<int>(excepcion);
        }
    }

    private sealed class UsuarioActual(Guid? id) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult(id);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("ControlAcceso");
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("ControlAcceso");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(TenantId);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private static Centro NuevoCentro(string nombre) => new(Guid.NewGuid(), Guid.NewGuid(), nombre);

    private static (CentrosQueryContextFalso Centros, Centro A, Centro B) DosCentros()
    {
        var centros = new CentrosQueryContextFalso();
        var a = NuevoCentro("Planta A");
        var b = NuevoCentro("Planta B");
        centros.ListaCentros.AddRange([a, b]);
        return (centros, a, b);
    }

    private static DirectorioRolesEnOrigen DirectorioConPortero()
    {
        var directorio = new DirectorioRolesEnOrigen();
        directorio.Asignar(Portero, TenantId, AutoridadSobreCuentas.RolControlAcceso);
        return directorio;
    }

    private static AsignarCentrosControlAccesoCommandHandler Asignador(
        Repositorio repo, DirectorioRolesEnOrigen directorio, CentrosQueryContextFalso centros, AlcanceDatosServiceFalso alcance,
        Guardado guardado, Guid? tenant = null, bool gestiona = true) =>
        new(repo, directorio, centros, alcance, new TenantActualFijo(tenant ?? TenantId), guardado,
            new Puerta(gestiona ? new[] { CapacidadInbound.GestionarInbound } : new[] { CapacidadInbound.ControlarAcceso }),
            new TransaccionDeComandoFalsa());

    [Fact]
    public async Task Los_Centros_publicables_son_exactamente_los_que_admite_la_asignacion_a_porteria()
    {
        var (centros, a, b) = DosCentros();
        var ausente = Guid.NewGuid();
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [a.Id, b.Id],
            centroIdsParaGestion: [a.Id, ausente]);
        var consulta = new ObtenerCentrosParaPublicarInformacionQueryHandler(
            new Puerta(CapacidadInbound.GestionarInbound), alcance, centros);
        var ofrecidos = await consulta.Handle(new ObtenerCentrosParaPublicarInformacionQuery(), default);
        ofrecidos!.Select(c => c.Id).Should().Equal([a.Id]);

        foreach (var id in new[] { a.Id, b.Id, ausente })
        {
            var comando = Asignador(new Repositorio(), DirectorioConPortero(), centros, alcance, new Guardado());
            var resultado = await comando.Handle(new AsignarCentrosControlAccesoCommand(Portero, [id], []), default);
            resultado.EsExitoso.Should().Be(ofrecidos!.Any(c => c.Id == id));
        }
    }

    [Fact]
    public async Task Quien_tiene_el_rol_solo_ve_los_Centros_que_le_asignaron_y_en_otro_Centro_del_Tenant_recibe_vacio()
    {
        var (centros, a, b) = DosCentros();
        var repo = new Repositorio();
        var guardado = new Guardado();

        var asigna = await Asignador(repo, DirectorioConPortero(), centros, new AlcanceDatosServiceFalso(), guardado)
            .Handle(new AsignarCentrosControlAccesoCommand(Portero, [a.Id], []), default);
        asigna.EsExitoso.Should().BeTrue();

        var mis = new ObtenerMisCentrosDeControlAccesoQueryHandler(
            repo, centros, new UsuarioActual(Portero), new Puerta(CapacidadInbound.ControlarAcceso));
        var resultado = await mis.Handle(new ObtenerMisCentrosDeControlAccesoQuery(), default);

        resultado.Should().ContainSingle().Which.CentroId.Should().Be(a.Id);
        resultado.Should().NotContain(c => c.CentroId == b.Id, "el otro Centro del mismo Tenant no se asignó");
    }

    [Fact]
    public async Task El_Centro_de_baja_solo_se_ofrece_si_esta_asignado_y_mientras_queden_salidas_pendientes()
    {
        var (centros, a, b) = DosCentros();
        a.MarcarComoEliminado(Portero);
        var ajeno = NuevoCentro("Planta C");
        var repo = new Repositorio();
        repo.Agregar(new UsuarioControlAccesoCentro(Portero, a.Id));
        repo.Agregar(new UsuarioControlAccesoCentro(Portero, b.Id));
        repo.Agregar(new UsuarioControlAccesoCentro(Guid.NewGuid(), ajeno.Id));
        repo.ConSalidasPendientes.Add(a.Id, a.Nombre);
        repo.ConSalidasPendientes.Add(ajeno.Id, ajeno.Nombre);
        var mis = new ObtenerMisCentrosDeControlAccesoQueryHandler(
            repo, centros, new UsuarioActual(Portero), new Puerta(CapacidadInbound.ControlarAcceso));

        (await mis.Handle(new(), default)).Should().Equal(
            new CentroDeControlAccesoDto(a.Id, a.Nombre) { SoloSalida = true },
            new CentroDeControlAccesoDto(b.Id, b.Nombre));

        repo.ConSalidasPendientes.Remove(a.Id);
        (await mis.Handle(new(), default)).Should().ContainSingle().Which.Should().Be(new CentroDeControlAccesoDto(b.Id, b.Nombre));
    }

    [Fact]
    public async Task Sin_asignaciones_la_lista_sale_vacia()
    {
        var (centros, _, _) = DosCentros();
        var mis = new ObtenerMisCentrosDeControlAccesoQueryHandler(
            new Repositorio(), centros, new UsuarioActual(Portero), new Puerta(CapacidadInbound.ControlarAcceso));

        (await mis.Handle(new ObtenerMisCentrosDeControlAccesoQuery(), default)).Should().BeEmpty();
    }

    [Fact]
    public async Task La_asignacion_de_otra_persona_no_se_ve()
    {
        var (centros, a, _) = DosCentros();
        var repo = new Repositorio();
        repo.Filas.Add(new UsuarioControlAccesoCentro(Guid.NewGuid(), a.Id));

        var mis = new ObtenerMisCentrosDeControlAccesoQueryHandler(
            repo, centros, new UsuarioActual(Portero), new Puerta(CapacidadInbound.ControlarAcceso));

        (await mis.Handle(new ObtenerMisCentrosDeControlAccesoQuery(), default)).Should().BeEmpty();
    }

    [Fact]
    public async Task Una_asignacion_a_un_Centro_que_ya_no_existe_no_aparece()
    {
        var (centros, _, _) = DosCentros();
        var repo = new Repositorio();
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, Guid.NewGuid()));

        var mis = new ObtenerMisCentrosDeControlAccesoQueryHandler(
            repo, centros, new UsuarioActual(Portero), new Puerta(CapacidadInbound.ControlarAcceso));

        (await mis.Handle(new ObtenerMisCentrosDeControlAccesoQuery(), default)).Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_usuario_actual_la_lista_sale_vacia()
    {
        var (centros, a, _) = DosCentros();
        var repo = new Repositorio();
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, a.Id));

        var mis = new ObtenerMisCentrosDeControlAccesoQueryHandler(
            repo, centros, new UsuarioActual(null), new Puerta(CapacidadInbound.ControlarAcceso));

        (await mis.Handle(new ObtenerMisCentrosDeControlAccesoQuery(), default)).Should().BeEmpty();
    }

    [Fact]
    public async Task Asignar_reemplaza_la_lista_entera_y_lista_vacia_deja_a_la_persona_sin_Centros()
    {
        var (centros, a, b) = DosCentros();
        var repo = new Repositorio();
        var guardado = new Guardado();
        var asignador = Asignador(repo, DirectorioConPortero(), centros, new AlcanceDatosServiceFalso(), guardado);

        await asignador.Handle(new AsignarCentrosControlAccesoCommand(Portero, [a.Id], []), default);
        await asignador.Handle(new AsignarCentrosControlAccesoCommand(Portero, [b.Id], [a.Id]), default);
        repo.Filas.Select(f => f.CentroId).Should().Equal(b.Id);

        var vacio = await asignador.Handle(new AsignarCentrosControlAccesoCommand(Portero, [], [b.Id]), default);
        vacio.EsExitoso.Should().BeTrue();
        repo.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Guardar_una_seleccion_antigua_no_retira_el_Centro_que_otra_persona_acaba_de_asignar()
    {
        var (centros, a, b) = DosCentros();
        var c = NuevoCentro("Planta C");
        centros.ListaCentros.Add(c);
        var repo = new Repositorio();
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, a.Id));
        var guardado = new Guardado();
        var alcance = new AlcanceDatosServiceFalso();
        var lectura = new ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler(
            repo, centros, alcance, new Puerta(CapacidadInbound.GestionarInbound));
        var asignador = Asignador(repo, DirectorioConPortero(), centros, alcance, guardado);

        // Las dos personas abrieron la pantalla con solo A marcado. La primera añade B y guarda.
        var partida = (await lectura.Handle(new ObtenerCentrosDeControlAccesoDeUsuarioQuery(Portero), default))
            .Select(centro => centro.CentroId).ToArray();
        partida.Should().Equal(a.Id);
        (await asignador.Handle(new AsignarCentrosControlAccesoCommand(Portero, [a.Id, b.Id], partida), default))
            .EsExitoso.Should().BeTrue();
        repo.Filas.Select(f => f.CentroId).Should().BeEquivalentTo([a.Id, b.Id]);

        // La segunda añade C desde su pantalla, que todavía no muestra B: guardar retiraría B sin haberlo visto.
        var antiguo = await asignador.Handle(new AsignarCentrosControlAccesoCommand(Portero, [a.Id, c.Id], partida), default);

        repo.Filas.Select(f => f.CentroId).Should().BeEquivalentTo([a.Id, b.Id]);
        antiguo.EsFallido.Should().BeTrue();
        antiguo.Error.Codigo.Should().Be(ControlAccesoErrores.CambioConcurrente.Codigo);
        guardado.Guardados.Should().Be(1, "el guardado rechazado no escribe");
    }

    [Fact]
    public async Task El_cotejo_toma_el_candado_de_la_cuenta_dentro_de_la_transaccion_y_antes_de_leer()
    {
        var (centros, a, _) = DosCentros();
        var repo = new Repositorio();
        var handler = new AsignarCentrosControlAccesoCommandHandler(
            repo, DirectorioConPortero(), centros, new AlcanceDatosServiceFalso(), new TenantActualFijo(TenantId), new Guardado(),
            new Puerta(CapacidadInbound.GestionarInbound), new TransaccionConRegistro(repo.Llamadas));

        (await handler.Handle(new AsignarCentrosControlAccesoCommand(Portero, [a.Id], []), default)).EsExitoso.Should().BeTrue();

        repo.Llamadas.Should().Equal("abrir transacción", $"bloquear:{TenantId}:{Portero}", $"leer:{Portero}",
            "bloquear vigencia", "cerrar transacción");
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    public async Task Cada_intento_revalida_la_cuenta_y_la_capacidad_despues_del_candado(int intentoDelCambio, bool pierdeCapacidad)
    {
        var (centros, a, _) = DosCentros();
        var repo = new Repositorio();
        var directorio = DirectorioConPortero();
        var puerta = new Puerta(CapacidadInbound.GestionarInbound);
        var guardado = new Guardado();
        var intento = 0;
        repo.AlTomarCandado = () =>
        {
            if (++intento != intentoDelCambio)
                return;

            if (pierdeCapacidad)
                puerta.Revocada = true;
            else
                directorio.Desactivar(Portero);
        };

        // Cuando se simula un reintento, la primera ejecución termina sin escrituras.
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, a.Id));
        var handler = new AsignarCentrosControlAccesoCommandHandler(
            repo, directorio, centros, new AlcanceDatosServiceFalso(), new TenantActualFijo(TenantId), guardado,
            puerta, new TransaccionConRegistro(repo.Llamadas, reintentar: intentoDelCambio == 2));

        var resultado = await handler.Handle(new AsignarCentrosControlAccesoCommand(Portero, [a.Id], [a.Id]), default);

        resultado.Error.Should().Be(pierdeCapacidad ? AutorizacionInboundErrores.SinCapacidad : ControlAccesoErrores.UsuarioNoValido);
        repo.Llamadas.Count(llamada => llamada == $"leer:{Portero}").Should().Be(intentoDelCambio - 1);
        guardado.Guardados.Should().Be(0);
    }

    [Theory]
    [InlineData("23505")]
    [InlineData("23503")]
    [InlineData(null)]
    public async Task Solo_el_SQLSTATE_de_unicidad_se_traduce_en_conflicto(string? estadoSql)
    {
        var (centros, a, _) = DosCentros();
        var excepcion = estadoSql is null
            ? new DbUpdateException("Error de guardado.")
            : new DbUpdateException("Error de guardado.", new ExcepcionPostgresFalsa(estadoSql));
        var handler = Asignador(new Repositorio(), DirectorioConPortero(), centros, new AlcanceDatosServiceFalso(), new Guardado(excepcion));
        var comando = new AsignarCentrosControlAccesoCommand(Portero, [a.Id], []);

        if (estadoSql == "23505")
            (await handler.Handle(comando, default)).Error.Should().Be(ControlAccesoErrores.CambioConcurrente);
        else
            (await FluentActions.Awaiting(() => handler.Handle(comando, default)).Should().ThrowAsync<DbUpdateException>())
                .Which.Should().BeSameAs(excepcion);
    }

    [Fact]
    public async Task La_baja_visible_se_conserva_hasta_desmarcarla_y_no_admite_otra_alta()
    {
        var (centros, a, b) = DosCentros();
        centros.ListaCentros.Remove(a);
        var repo = new Repositorio();
        repo.DeBaja.Add(a.Id, (a.Nombre, a.ClienteId));
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, a.Id));
        var guardado = new Guardado();
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [a.ClienteId, b.ClienteId], centroIdsParaGestion: [b.Id]);
        var handler = Asignador(repo, DirectorioConPortero(), centros, cartera, guardado);

        var antesDeLaBaja = await handler.Handle(new(Portero, [], [a.Id]), default);
        antesDeLaBaja.Error.Should().Be(ControlAccesoErrores.CambioConcurrente);
        guardado.Guardados.Should().Be(0);

        (await handler.Handle(new(Portero, [b.Id, a.Id], [a.Id]) { CentroIdsDeBajaDePartida = [a.Id] }, default))
            .EsExitoso.Should().BeTrue();
        repo.Filas.Select(f => f.CentroId).Should().BeEquivalentTo([a.Id, b.Id]);
        (await handler.Handle(new(Portero, [b.Id], [b.Id, a.Id]) { CentroIdsDeBajaDePartida = [a.Id] }, default))
            .EsExitoso.Should().BeTrue();

        var alta = await handler.Handle(new(Portero, [a.Id], [b.Id]), default);
        alta.Error.Should().Be(ControlAccesoErrores.CentroNoEncontrado);
        repo.Filas.Should().ContainSingle().Which.CentroId.Should().Be(b.Id);
        guardado.Guardados.Should().Be(2);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task Solo_avisa_de_entradas_abiertas_con_lectura_completa_de_la_bitacora(
        bool leeInbound, bool sinRecorte, bool avisa)
    {
        var (centros, a, b) = DosCentros();
        centros.ListaCentros.Clear();
        var repo = new Repositorio();
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, a.Id));
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, b.Id));
        repo.DeBaja.Add(a.Id, (a.Nombre, a.ClienteId));
        repo.DeBaja.Add(b.Id, (b.Nombre, b.ClienteId));
        repo.ConSalidasPendientes.Add(a.Id, a.Nombre);
        var puerta = leeInbound
            ? new Puerta(CapacidadInbound.GestionarInbound, CapacidadInbound.LeerInbound)
            : new Puerta(CapacidadInbound.GestionarInbound);
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: sinRecorte, clienteIdsVisibles: [a.ClienteId, b.ClienteId]);
        var lectura = new ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler(repo, centros, cartera, puerta);

        var resultado = await lectura.Handle(new(Portero), default);

        resultado.Should().Equal(
            new CentroDeControlAccesoDto(a.Id, a.Nombre) { SoloSalida = true, HayEntradasAbiertas = avisa },
            new CentroDeControlAccesoDto(b.Id, b.Nombre) { SoloSalida = true });
    }

    [Fact]
    public async Task Desde_el_portal_no_se_ve_ni_se_retira_la_baja_aunque_el_Cliente_empresarial_sea_visible()
    {
        var (centros, a, _) = DosCentros();
        centros.ListaCentros.Remove(a);
        var repo = new Repositorio();
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, a.Id));
        repo.DeBaja.Add(a.Id, (a.Nombre, a.ClienteId));
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [a.ClienteId], centroIdsParaGestion: [], ladoDeGestion: false);
        // Concedemos la capacidad para aislar la comprobación de OperaDesdeElLadoDeGestionAsync.
        var lectura = new ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler(
            repo, centros, cartera, new Puerta(CapacidadInbound.GestionarInbound));
        (await lectura.Handle(new(Portero), default)).Should().BeEmpty();

        var retirar = new AsignarCentrosControlAccesoCommand(Portero, [], [a.Id]) { CentroIdsDeBajaDePartida = [a.Id] };
        var resultado = await Asignador(repo, DirectorioConPortero(), centros, cartera, new Guardado()).Handle(retirar, default);

        resultado.Error.Should().Be(ControlAccesoErrores.CambioConcurrente);
        repo.CentrosBloqueados.Should().BeEmpty();
        repo.Filas.Should().ContainSingle().Which.CentroId.Should().Be(a.Id);
    }

    [Fact]
    public async Task Si_el_Centro_se_restaura_mientras_se_espera_el_cerrojo_no_se_retira_la_asignacion()
    {
        var (centros, a, _) = DosCentros();
        centros.ListaCentros.Remove(a);
        var repo = new Repositorio();
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, a.Id));
        repo.DeBaja.Add(a.Id, (a.Nombre, a.ClienteId));
        repo.AlBloquearVigencia = () =>
        {
            repo.DeBaja.Remove(a.Id);
            centros.ListaCentros.Add(a);
        };
        var retirar = new AsignarCentrosControlAccesoCommand(Portero, [], [a.Id]) { CentroIdsDeBajaDePartida = [a.Id] };
        var resultado = await Asignador(repo, DirectorioConPortero(), centros, new AlcanceDatosServiceFalso(), new Guardado())
            .Handle(retirar, default);

        repo.CentrosBloqueados.Should().Equal(a.Id);
        resultado.Error.Should().Be(ControlAccesoErrores.CambioConcurrente);
        repo.Filas.Should().ContainSingle().Which.CentroId.Should().Be(a.Id);
    }

    [Fact]
    public async Task Si_al_releer_aparece_una_baja_sin_cerrojo_no_se_retira_ninguna_asignacion()
    {
        var (centros, a, b) = DosCentros();
        centros.ListaCentros.Remove(b);
        var repo = new Repositorio();
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, a.Id));
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, b.Id));
        repo.AlBloquearVigencia = () => repo.DeBaja.Add(b.Id, (b.Nombre, b.ClienteId));
        var guardado = new Guardado();
        // Ambas listas de partida coinciden con la segunda lectura. Solo falta el cerrojo de B.
        var retirar = new AsignarCentrosControlAccesoCommand(Portero, [], [a.Id, b.Id]) { CentroIdsDeBajaDePartida = [b.Id] };
        var resultado = await Asignador(repo, DirectorioConPortero(), centros, new AlcanceDatosServiceFalso(), guardado)
            .Handle(retirar, default);

        repo.CentrosBloqueados.Should().Equal(a.Id);
        resultado.Error.Should().Be(ControlAccesoErrores.CambioConcurrente);
        repo.Filas.Select(f => f.CentroId).Should().BeEquivalentTo([a.Id, b.Id]);
        guardado.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Desmarcar_los_Centros_visibles_conserva_las_asignaciones_invisibles_incluso_de_baja()
    {
        var (centros, a, b) = DosCentros();
        var repo = new Repositorio();
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, a.Id));
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, b.Id));
        var bajaVisible = new Centro(a.ClienteId, a.EmpresaId, "Planta C");
        var bajaOculta = new Centro(b.ClienteId, b.EmpresaId, "Planta D");
        var ausente = Guid.NewGuid();
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, ausente));
        foreach (var baja in new[] { bajaVisible, bajaOculta })
        {
            repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, baja.Id));
            repo.DeBaja.Add(baja.Id, (baja.Nombre, baja.ClienteId));
        }
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [a.ClienteId], centroIdsParaGestion: [a.Id]);
        var lectura = new ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler(
            repo, centros, alcance, new Puerta(CapacidadInbound.GestionarInbound));
        var partida = (await lectura.Handle(new ObtenerCentrosDeControlAccesoDeUsuarioQuery(Portero), default))
            .Select(centro => centro.CentroId).ToArray();

        partida.Should().Equal(a.Id, bajaVisible.Id);
        var resultado = await Asignador(repo, DirectorioConPortero(), centros, alcance, new Guardado())
            .Handle(new AsignarCentrosControlAccesoCommand(Portero, [], partida) { CentroIdsDeBajaDePartida = [bajaVisible.Id] }, default);

        resultado.EsExitoso.Should().BeTrue();
        repo.CentrosBloqueados.Should().BeEquivalentTo([a.Id, bajaVisible.Id]);
        repo.Filas.Select(f => f.CentroId).Should().BeEquivalentTo([b.Id, bajaOculta.Id, ausente]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_seleccion_de_partida_que_ya_no_es_visible_es_un_conflicto(bool retiradaPorOtraPersona)
    {
        var (centros, a, b) = DosCentros();
        var repo = new Repositorio();
        var guardado = new Guardado();
        var asignacion = new UsuarioControlAccesoCentro(Portero, a.Id);
        repo.Filas.Add(asignacion);
        if (retiradaPorOtraPersona)
            repo.Filas.Remove(asignacion);
        else
            centros.ListaCentros.Remove(a);

        // A figuraba en la selección de partida y sigue marcado en el formulario antiguo.
        var resultado = await Asignador(repo, DirectorioConPortero(), centros, new AlcanceDatosServiceFalso(), guardado)
            .Handle(new AsignarCentrosControlAccesoCommand(Portero, [a.Id, b.Id], [a.Id]), default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ControlAccesoErrores.CambioConcurrente.Codigo);
        if (retiradaPorOtraPersona)
            repo.Filas.Should().BeEmpty();
        else
            repo.Filas.Should().ContainSingle().Which.Should().BeSameAs(asignacion);
        guardado.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Asignar_lo_mismo_otra_vez_no_guarda_nada()
    {
        var (centros, a, _) = DosCentros();
        var repo = new Repositorio();
        var guardado = new Guardado();
        var asignador = Asignador(repo, DirectorioConPortero(), centros, new AlcanceDatosServiceFalso(), guardado);

        await asignador.Handle(new AsignarCentrosControlAccesoCommand(Portero, [a.Id, a.Id], []), default);
        guardado.Guardados.Should().Be(1);
        repo.Filas.Should().ContainSingle();

        await asignador.Handle(new AsignarCentrosControlAccesoCommand(Portero, [a.Id], [a.Id]), default);
        guardado.Guardados.Should().Be(1, "sin cambios no hay escritura");
    }

    [Fact]
    public async Task Un_Centro_que_no_existe_en_el_Tenant_se_rechaza_sin_escribir()
    {
        var (centros, _, _) = DosCentros();
        var repo = new Repositorio();
        var guardado = new Guardado();

        var resultado = await Asignador(repo, DirectorioConPortero(), centros, new AlcanceDatosServiceFalso(), guardado)
            .Handle(new AsignarCentrosControlAccesoCommand(Portero, [Guid.NewGuid()], []), default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ControlAccesoErrores.CentroNoEncontrado.Codigo);
        repo.CentrosBloqueados.Should().BeEmpty();
        repo.Filas.Should().BeEmpty();
        guardado.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Un_Centro_fuera_del_alcance_de_quien_asigna_se_rechaza_con_el_mismo_error()
    {
        var (centros, a, b) = DosCentros();
        var repo = new Repositorio();
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsParaGestion: [a.Id]);

        var resultado = await Asignador(repo, DirectorioConPortero(), centros, alcance, new Guardado())
            .Handle(new AsignarCentrosControlAccesoCommand(Portero, [a.Id, b.Id], []), default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ControlAccesoErrores.CentroNoEncontrado.Codigo);
        repo.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Solo_se_asigna_a_una_cuenta_activa_del_Tenant_con_el_rol()
    {
        var (centros, a, _) = DosCentros();
        var otroRol = Guid.NewGuid();
        var desactivada = Guid.NewGuid();
        var directorio = DirectorioConPortero();
        directorio.Asignar(otroRol, TenantId, "GestorCae");
        directorio.Asignar(desactivada, TenantId, AutoridadSobreCuentas.RolControlAcceso);
        directorio.Desactivar(desactivada);
        var ajena = Guid.NewGuid(); // con el rol, pero en otro Tenant
        directorio.Asignar(ajena, Guid.NewGuid(), AutoridadSobreCuentas.RolControlAcceso);

        foreach (var usuario in new[] { otroRol, desactivada, ajena, Guid.NewGuid() })
        {
            var repo = new Repositorio();
            var resultado = await Asignador(repo, directorio, centros, new AlcanceDatosServiceFalso(), new Guardado())
                .Handle(new AsignarCentrosControlAccesoCommand(usuario, [a.Id], []), default);

            resultado.EsFallido.Should().BeTrue();
            resultado.Error.Codigo.Should().Be(ControlAccesoErrores.UsuarioNoValido.Codigo);
            repo.Filas.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Sin_Tenant_activo_falla_cerrado()
    {
        var (centros, a, _) = DosCentros();
        var handler = new AsignarCentrosControlAccesoCommandHandler(
            new Repositorio(), DirectorioConPortero(), centros, new AlcanceDatosServiceFalso(),
            new TenantActualFijo(null), new Guardado(), new Puerta(CapacidadInbound.GestionarInbound), new TransaccionDeComandoFalsa());

        var resultado = await handler.Handle(new AsignarCentrosControlAccesoCommand(Portero, [a.Id], []), default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ControlAccesoErrores.UsuarioNoValido.Codigo);
    }

    [Fact]
    public async Task Quien_no_gestiona_Inbound_no_puede_asignar_aunque_controle_acceso()
    {
        var (centros, a, _) = DosCentros();
        var repo = new Repositorio();

        var resultado = await Asignador(repo, DirectorioConPortero(), centros, new AlcanceDatosServiceFalso(), new Guardado(), gestiona: false)
            .Handle(new AsignarCentrosControlAccesoCommand(Portero, [a.Id], []), default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);
        repo.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task La_lectura_de_Centros_de_una_persona_para_el_drawer_pide_gestionar_y_solo_trae_Centros_existentes()
    {
        var (centros, a, _) = DosCentros();
        var repo = new Repositorio();
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, a.Id));
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, Guid.NewGuid()));

        var gestor = new ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler(
            repo, centros, new AlcanceDatosServiceFalso(), new Puerta(CapacidadInbound.GestionarInbound));
        (await gestor.Handle(new ObtenerCentrosDeControlAccesoDeUsuarioQuery(Portero), default))
            .Should().ContainSingle().Which.CentroId.Should().Be(a.Id);

        var sinGestion = new ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler(
            repo, centros, new AlcanceDatosServiceFalso(), new Puerta(CapacidadInbound.ControlarAcceso));
        (await sinGestion.Handle(new ObtenerCentrosDeControlAccesoDeUsuarioQuery(Portero), default)).Should().BeEmpty();
    }

    [Fact]
    public async Task Quien_asigna_con_alcance_parcial_no_retira_ni_ve_las_asignaciones_de_Centros_fuera_de_su_alcance()
    {
        var (centros, a, b) = DosCentros();
        var repo = new Repositorio();
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, a.Id));
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, b.Id));
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsParaGestion: [a.Id]);

        // Lista vacía: solo retira lo que está en su alcance (A); la asignación a B, ajena a su cartera, sigue.
        var resultado = await Asignador(repo, DirectorioConPortero(), centros, alcance, new Guardado())
            .Handle(new AsignarCentrosControlAccesoCommand(Portero, [], [a.Id]), default);

        resultado.EsExitoso.Should().BeTrue();
        repo.Filas.Should().ContainSingle().Which.CentroId.Should().Be(b.Id);

        // La lectura del drawer tampoco nombra el Centro de fuera de su alcance.
        repo.Filas.Add(new UsuarioControlAccesoCentro(Portero, a.Id));
        var lectura = new ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler(
            repo, centros, alcance, new Puerta(CapacidadInbound.GestionarInbound));
        (await lectura.Handle(new ObtenerCentrosDeControlAccesoDeUsuarioQuery(Portero), default))
            .Should().ContainSingle().Which.CentroId.Should().Be(a.Id);
    }
}
