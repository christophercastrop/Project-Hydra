using CaeManager.Application.Inbound.AccesoFisico.IngresosTec;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Mis ingresos del Tenant TEC (AF-15): <c>app_inbound_tec_ingresos(p_desde, p_hasta)</c> bajo <c>cae_app_runtime</c> con el
/// contexto firmado. El Tenant TEC lee las entradas, con su salida, que el Tenant TCE registró de sus Trabajadores (origen el
/// Tenant TEC del contexto) por contratos de acceso que pasan el gate D10. Los Trabajadores de una subcontrata, que es otro
/// Tenant TEC, quedan fuera (X-9), y el emparejado solo mira registros del mismo contrato de acceso que la entrada: ni una
/// salida ni una entrada por el contrato de otro Tenant TEC principal cuentan (X-9). Sin quién registró, ni punto de acceso,
/// ni veredicto (P-4).
/// </summary>
public class IngresosTecBajoRuntimeTests : IAsyncLifetime
{
    private const string Funcion = "public.app_inbound_tec_ingresos(date, date)";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Logística Delta Sur S.A.");
    private readonly Tenant _tec = new("Montajes Moncayo S.L.");
    private readonly Tenant _otroTec = new("Otro Tenant TEC de prueba");
    private readonly Guid _usuarioTec = Guid.NewGuid();
    private readonly Guid _usuarioOtroTec = Guid.NewGuid();
    private readonly Guid _porteroTce = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();
    private DateOnly Desde => _hoy.AddDays(-5);
    private DateOnly Hasta => _hoy.AddDays(-1);

    // Trabajadores de su Tenant TEC: la bitácora del Tenant TCE los nombra sin FK, y la función solo devuelve filas de un
    // Trabajador del Tenant TEC del contexto que existe y no está eliminado ni anonimizado (EndureceFuncionesDefinerInbound).
    private Guid _luis;
    private Guid _deSubcontrata;
    private Guid _deOtroTec;

    private Guid _centroNorte;
    private Guid _centroSur;
    private Guid _centroFinalizado;
    private Guid _centroOtroTec;

    // Momentos de las filas de Luis en el Centro norte.
    private DateTime _entradaConSalida;
    private DateTime _salida;
    private DateTime _entradaSinSalida;
    private DateTime _entradaRepetida;
    private DateTime _salidaRepetida;

    // Bordes del rango en el Centro sur.
    private DateTime _primerInstanteDelRango;
    private DateTime _antesDelRango;
    private DateTime _despuesDelRango;

    // Coordenadas cruzadas en el Centro sur, dentro del rango.
    private DateTime _origenAjeno;
    private DateTime _trabajadorAjeno;

    // X-9 en el emparejado: dos Centros, cada uno con un contrato del Tenant TEC (A) y otro de otro Tenant TEC principal (B),
    // en un día fuera del rango de los demás tests para no tocar sus recuentos.
    private DateOnly DiaCompartido => _hoy.AddDays(-7);
    private Guid _centroSalidaAjena;
    private Guid _centroEntradaAjena;
    private DateTime _entradaConSalidaAjena;
    private DateTime _salidaAjena;
    private DateTime _entradaConIntermediaAjena;
    private DateTime _intermediaAjena;
    private DateTime _salidaPropiaTrasIntermedia;

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(_tce.Id);
        await contexto.Database.MigrateAsync();
        contexto.Tenants.AddRange(_tce, _tec, _otroTec);

        var cliente = Empresa.CrearComoCliente("Cliente empresarial de Delta Sur", "B10380186", false, null, null);
        var contratista = new Empresa("Montajes Moncayo S.L.", "B10380194");
        var otroContratista = new Empresa("Otro contratista de prueba", "B10380202");
        contexto.Empresas.AddRange(cliente, contratista, otroContratista);
        var norte = new Centro(cliente.Id, cliente.Id, "Nave logística norte");
        var sur = new Centro(cliente.Id, cliente.Id, "Nave logística sur");
        var finalizado = new Centro(cliente.Id, cliente.Id, "Almacén cerrado");
        var delOtroTec = new Centro(cliente.Id, cliente.Id, "Muelle del otro contratista");
        var salidaAjena = new Centro(cliente.Id, cliente.Id, "Muelle compartido");
        var entradaAjena = new Centro(cliente.Id, cliente.Id, "Patio compartido");
        contexto.Centros.AddRange(norte, sur, finalizado, delOtroTec, salidaAjena, entradaAjena);
        await contexto.SaveChangesAsync();
        _centroNorte = norte.Id;
        _centroSur = sur.Id;
        _centroFinalizado = finalizado.Id;
        _centroOtroTec = delOtroTec.Id;
        _centroSalidaAjena = salidaAjena.Id;
        _centroEntradaAjena = entradaAjena.Id;

        _luis = (await TrabajadoresAsync(_tec.Id, "Luis"))[0];
        var delOtroTecTrabajadores = await TrabajadoresAsync(_otroTec.Id, "Eva", "Ana");
        (_deSubcontrata, _deOtroTec) = (delOtroTecTrabajadores[0], delOtroTecTrabajadores[1]);

        ContratoAcceso Contrato(Guid centro, Empresa empresa, Guid tenantContratista)
        {
            var c = ContratoAcceso.Crear(cliente.Id, centro, empresa.Id, _hoy.AddDays(-10), null, null);
            c.VincularTenantContratista(tenantContratista);
            contexto.ContratosAcceso.Add(c);
            return c;
        }

        var contratoNorte = Contrato(norte.Id, contratista, _tec.Id);
        var contratoSur = Contrato(sur.Id, contratista, _tec.Id);
        var contratoFinalizado = Contrato(finalizado.Id, contratista, _tec.Id);
        contratoFinalizado.Finalizar(_hoy.AddDays(-1));
        var contratoOtroTec = Contrato(delOtroTec.Id, otroContratista, _otroTec.Id);
        var contratoSalidaAjenaA = Contrato(salidaAjena.Id, contratista, _tec.Id);
        var contratoSalidaAjenaB = Contrato(salidaAjena.Id, otroContratista, _otroTec.Id);
        var contratoEntradaAjenaA = Contrato(entradaAjena.Id, contratista, _tec.Id);
        var contratoEntradaAjenaB = Contrato(entradaAjena.Id, otroContratista, _otroTec.Id);
        contexto.ProductosContratados.Add(LineaInbound());

        var credencialLuis = Emitir(_tec.Id, _luis);
        var credencialSubcontrata = Emitir(_otroTec.Id, _deSubcontrata);
        var credencialOtroTec = Emitir(_otroTec.Id, _deOtroTec);
        var credencialOrigenAjeno = Emitir(_otroTec.Id, _luis);
        var credencialTrabajadorAjeno = Emitir(_tec.Id, _deOtroTec);
        contexto.CredencialesAcceso.AddRange(
            credencialLuis, credencialSubcontrata, credencialOtroTec, credencialOrigenAjeno, credencialTrabajadorAjeno);
        await contexto.SaveChangesAsync();

        var dia = _hoy.AddDays(-3);
        _entradaConSalida = DiaDeNegocio.InicioEnUtc(dia).AddHours(7);
        _salida = _entradaConSalida.AddHours(8);
        _entradaSinSalida = DiaDeNegocio.InicioEnUtc(dia.AddDays(1)).AddHours(7);
        _entradaRepetida = _entradaSinSalida.AddHours(2);
        _salidaRepetida = _entradaRepetida.AddHours(3);
        _primerInstanteDelRango = DiaDeNegocio.InicioEnUtc(Desde);
        _antesDelRango = _primerInstanteDelRango.AddMinutes(-30);
        _despuesDelRango = DiaDeNegocio.InicioEnUtc(Hasta.AddDays(1));
        _entradaConSalidaAjena = DiaDeNegocio.InicioEnUtc(DiaCompartido).AddHours(7);
        _salidaAjena = _entradaConSalidaAjena.AddHours(4);
        _entradaConIntermediaAjena = DiaDeNegocio.InicioEnUtc(DiaCompartido).AddHours(8);
        _intermediaAjena = _entradaConIntermediaAjena.AddHours(1);
        _salidaPropiaTrasIntermedia = _entradaConIntermediaAjena.AddHours(3);
        _origenAjeno = DiaDeNegocio.InicioEnUtc(Hasta).AddHours(10);
        _trabajadorAjeno = DiaDeNegocio.InicioEnUtc(Hasta).AddHours(11);

        var luis = new RegistroAcceso.Sujeto(credencialLuis.Id, _tec.Id, _luis, "Instantánea que no debe salir");
        contexto.RegistrosAcceso.AddRange(
            Registro(TipoRegistroAcceso.Entrada, contratoNorte, luis, _entradaConSalida),
            Registro(TipoRegistroAcceso.Salida, contratoNorte, luis, _salida, MedioRegistroAcceso.LectorTercero),
            // Una segunda salida antes de la siguiente entrada: la salida de la entrada es la primera por hora, no la última.
            Registro(TipoRegistroAcceso.Salida, contratoNorte, luis, _salida.AddHours(1), MedioRegistroAcceso.Manual),
            // La primera entrada del día siguiente se queda sin salida: entre ella y la salida hay otra entrada.
            Registro(TipoRegistroAcceso.Entrada, contratoNorte, luis, _entradaSinSalida),
            Registro(TipoRegistroAcceso.Entrada, contratoNorte, luis, _entradaRepetida, MedioRegistroAcceso.Manual),
            Registro(TipoRegistroAcceso.Salida, contratoNorte, luis, _salidaRepetida),
            Registro(TipoRegistroAcceso.Entrada, contratoSur, luis, _antesDelRango),
            Registro(TipoRegistroAcceso.Entrada, contratoSur, luis, _primerInstanteDelRango),
            Registro(TipoRegistroAcceso.Entrada, contratoSur, luis, _despuesDelRango),
            // El contrato Finalizado no pasa el gate D10 aunque la entrada sea de un Trabajador propio.
            Registro(TipoRegistroAcceso.Entrada, contratoFinalizado, luis, _entradaConSalida),
            // Un Trabajador de una subcontrata (otro Tenant TEC) en el contrato vinculado al Tenant TEC: X-9.
            Registro(TipoRegistroAcceso.Entrada, contratoNorte,
                new RegistroAcceso.Sujeto(credencialSubcontrata.Id, _otroTec.Id, _deSubcontrata, "Trabajador de la subcontrata"),
                _entradaConSalida),
            Registro(TipoRegistroAcceso.Entrada, contratoOtroTec,
                new RegistroAcceso.Sujeto(credencialOtroTec.Id, _otroTec.Id, _deOtroTec, "Trabajador del otro Tenant TEC"),
                _entradaConSalida),
            // X-9: Luis entra por el contrato del Tenant TEC (A) y sale por el de otro Tenant TEC principal (B).
            Registro(TipoRegistroAcceso.Entrada, contratoSalidaAjenaA, luis, _entradaConSalidaAjena),
            Registro(TipoRegistroAcceso.Salida, contratoSalidaAjenaB, luis, _salidaAjena, MedioRegistroAcceso.LectorTercero),
            // X-9: una entrada por B entre la entrada y la salida por A no corta el emparejado de A.
            Registro(TipoRegistroAcceso.Entrada, contratoEntradaAjenaA, luis, _entradaConIntermediaAjena),
            Registro(TipoRegistroAcceso.Entrada, contratoEntradaAjenaB, luis, _intermediaAjena, MedioRegistroAcceso.Manual),
            Registro(TipoRegistroAcceso.Salida, contratoEntradaAjenaA, luis, _salidaPropiaTrasIntermedia, MedioRegistroAcceso.Manual),
            // Coordenadas cruzadas, cada una excluida por una sola regla: origen de otro Tenant TEC con el Id de un Trabajador
            // vivo del Tenant TEC (la regla del origen), y origen del Tenant TEC con el Id de un Trabajador vivo de otro Tenant
            // TEC (la regla del Tenant del Trabajador, EndureceFuncionesDefinerInbound).
            // Cada una con su propia credencial: la FK de la bitácora exige que la credencial sea del mismo origen y Trabajador.
            Registro(TipoRegistroAcceso.Entrada, contratoSur,
                new RegistroAcceso.Sujeto(credencialOrigenAjeno.Id, _otroTec.Id, _luis, "Origen ajeno"), _origenAjeno),
            Registro(TipoRegistroAcceso.Entrada, contratoSur,
                new RegistroAcceso.Sujeto(credencialTrabajadorAjeno.Id, _tec.Id, _deOtroTec, "Trabajador ajeno"), _trabajadorAjeno));
        await contexto.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Cada_entrada_lleva_su_primera_salida_sin_otra_entrada_entre_las_dos()
    {
        var filas = (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec, Desde, Hasta)).Where(f => f.CentroId == _centroNorte).ToList();

        filas.Should().Equal(
            new Fila(_tce.Id, _tce.Nombre, _centroNorte, "Nave logística norte", _luis, _entradaRepetida, "Manual", _salidaRepetida, "PorteriaWeb"),
            new Fila(_tce.Id, _tce.Nombre, _centroNorte, "Nave logística norte", _luis, _entradaSinSalida, "PorteriaWeb", null, null),
            new Fila(_tce.Id, _tce.Nombre, _centroNorte, "Nave logística norte", _luis, _entradaConSalida, "PorteriaWeb", _salida, "LectorTercero"));
    }

    [Fact]
    public async Task Una_salida_por_el_contrato_de_otro_Tenant_TEC_principal_no_se_empareja_y_la_entrada_queda_sin_salida()
    {
        var filas = (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec, DiaCompartido, DiaCompartido))
            .Where(f => f.CentroId == _centroSalidaAjena).ToList();

        filas.Should().Equal(
            [new Fila(_tce.Id, _tce.Nombre, _centroSalidaAjena, "Muelle compartido", _luis, _entradaConSalidaAjena, "PorteriaWeb", null, null)],
            "X-9: ni la hora ni el medio de una salida registrada por el contrato de otro Tenant TEC principal");
        (await RegistrosAsync(_centroSalidaAjena, "Salida")).Should().Be(1,
            "control: la salida por el otro contrato existe, en el mismo Centro, del mismo Trabajador y después de la entrada");
    }

    [Fact]
    public async Task Una_entrada_por_el_contrato_de_otro_Tenant_TEC_principal_no_corta_el_emparejado()
    {
        var filas = (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec, DiaCompartido, DiaCompartido))
            .Where(f => f.CentroId == _centroEntradaAjena).ToList();

        filas.Should().Equal(
            [new Fila(_tce.Id, _tce.Nombre, _centroEntradaAjena, "Patio compartido", _luis, _entradaConIntermediaAjena, "PorteriaWeb",
                _salidaPropiaTrasIntermedia, "Manual")],
            "X-9: la entrada por el otro contrato ni sale ni corta el emparejado del contrato del Tenant TEC");
        (await RegistrosAsync(_centroEntradaAjena, "Entrada")).Should().Be(2,
            "control: la entrada intermedia por el otro contrato existe, entre la entrada y la salida por el contrato propio");
    }

    [Fact]
    public async Task Rectificar_una_entrada_fuera_del_rango_no_fabrica_una_salida_de_la_anterior()
    {
        await using var contexto = Contexto(_tce.Id);
        var ultima = await contexto.RegistrosAcceso.SingleAsync(r => r.CentroId == _centroSur && r.OcurridoEnUtc == _despuesDelRango);
        contexto.RegistrosAcceso.Add(RegistroAcceso.Rectificar(ultima, DateTime.UtcNow, _porteroTce, Guid.NewGuid()));
        await contexto.SaveChangesAsync();

        var todas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec, Desde.AddDays(-1), Hasta.AddDays(1));
        todas.Where(f => f.CentroId == _centroSur).Select(f => f.EntradaUtc)
            .Should().Equal(_primerInstanteDelRango, _antesDelRango);
        var acotadas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec, Desde, Hasta);
        var anterior = acotadas.Single(f => f.CentroId == _centroSur);
        anterior.EntradaUtc.Should().Be(_primerInstanteDelRango);
        anterior.SalidaUtc.Should().BeNull();
    }

    [Fact]
    public async Task El_rango_son_dias_peninsulares_de_la_entrada_ambos_incluidos()
    {
        var sur = (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec, Desde, Hasta)).Where(f => f.CentroId == _centroSur).ToList();

        sur.Select(f => f.EntradaUtc).Should().Equal([_primerInstanteDelRango],
            "la medianoche peninsular del primer día entra; media hora antes y la medianoche siguiente al último día, no");
        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec, Desde.AddDays(-1), Hasta.AddDays(1)))
            .Where(f => f.CentroId == _centroSur).Should().HaveCount(3, "control: las tres entradas existen y las quita el rango");
        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec, Hasta, Desde)).Should().BeEmpty("el rango al revés no da nada");
    }

    [Fact]
    public async Task La_funcion_admite_92_dias_inclusivos_y_no_devuelve_filas_con_93()
    {
        var fin92 = Desde.AddDays(91);
        var fin93 = Desde.AddDays(92);
        ObtenerIngresosTecQuery.DiasDelRango(Desde, fin92).Should().Be(ObtenerIngresosTecQuery.DiasMaximos);

        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec, Desde, fin92))
            .Should().Contain(f => f.EntradaUtc == _primerInstanteDelRango, "entra la medianoche peninsular del primer día");
        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec, Desde, fin93)).Should().BeEmpty(
            "el mismo ingreso queda dentro de las fechas, pero el rango supera los 92 días de la consulta");
    }

    [Fact]
    public async Task Ni_el_contrato_que_no_pasa_el_gate_D10_ni_los_Trabajadores_de_una_subcontrata_salen()
    {
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec, Desde, Hasta);

        filas.Should().NotBeEmpty("control: el Tenant TEC sí lee sus ingresos");
        filas.Should().OnlyContain(f => f.TrabajadorOrigenId == _luis, "X-9: un Trabajador de otro origen no es del Tenant TEC del contexto");
        filas.Should().NotContain(f => f.CentroId == _centroFinalizado, "el contrato Finalizado no pasa el gate D10");
        (await EntradasAsync(_centroFinalizado)).Should().Be(1, "control: la entrada del contrato Finalizado existe y la quita la función");
        (await EntradasDeOrigenAsync(_otroTec.Id, _centroNorte)).Should().Be(1, "control: la entrada de la subcontrata existe");
    }

    [Fact]
    public async Task Un_Trabajador_anonimizado_o_eliminado_no_da_ingresos_y_el_vivo_si()
    {
        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec, Desde, Hasta)).Should().Contain(f => f.TrabajadorOrigenId == _luis,
            "control de partida");
        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec, Desde, Hasta)).Should().ContainSingle(
            f => f.TrabajadorOrigenId == _deOtroTec, "control de partida");

        await using (var contexto = Contexto(_tec.Id))
        {
            (await contexto.Trabajadores.SingleAsync(t => t.Id == _luis)).Anonimizar(DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec, Desde, Hasta)).Should().BeEmpty(
            "el único Trabajador del Tenant TEC con ingresos está anonimizado");
        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec, Desde, Hasta)).Should().ContainSingle(
            f => f.TrabajadorOrigenId == _deOtroTec, "control: el Trabajador vivo del otro Tenant TEC sigue dando su ingreso");

        await using (var contexto = Contexto(_otroTec.Id))
        {
            (await contexto.Trabajadores.SingleAsync(t => t.Id == _deOtroTec)).MarcarComoEliminado(_usuarioOtroTec);
            await contexto.SaveChangesAsync();
        }

        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec, Desde, Hasta)).Should().BeEmpty("un Trabajador eliminado tampoco");
        (await EntradasDeOrigenAsync(_tec.Id, _centroNorte)).Should().BeGreaterThan(0,
            "control: la bitácora del Tenant TCE sigue intacta; lo que quita las filas es la función");
    }

    [Fact]
    public async Task El_origen_de_la_entrada_y_el_Tenant_del_Trabajador_excluyen_cada_uno_por_si_solo()
    {
        var entradas = (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec, Desde, Hasta)).Select(f => f.EntradaUtc).ToList();

        entradas.Should().Contain(_primerInstanteDelRango, "control: la entrada de Luis en el Centro sur, en el rango, sí sale");
        entradas.Should().NotContain(_origenAjeno, "el Trabajador es del Tenant TEC, pero la entrada es de otro origen");
        entradas.Should().NotContain(_trabajadorAjeno, "el origen es el Tenant TEC, pero el Trabajador vive en otro Tenant TEC");
        (await EntradasEnAsync(_origenAjeno)).Should().Be(1, "control: la entrada de origen ajeno existe");
        (await EntradasEnAsync(_trabajadorAjeno)).Should().Be(1, "control: la entrada del Trabajador ajeno existe");
    }

    private async Task<long> EntradasEnAsync(DateTime instante)
    {
        // Identidad propietaria: ve las filas sin la RLS.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """SELECT count(*) FROM public."RegistrosAcceso" WHERE "CentroId" = @centro AND "OcurridoEnUtc" = @instante;""", conexion);
        comando.Parameters.AddWithValue("centro", _centroSur);
        comando.Parameters.AddWithValue("instante", instante);
        return (long)(await comando.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task Otro_Tenant_TEC_no_ve_los_ingresos_del_Tenant_TEC_aunque_la_GUC_lo_diga()
    {
        var delOtro = await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec, Desde, Hasta);

        delOtro.Should().ContainSingle("control: el otro Tenant TEC lee el ingreso de su propio Trabajador")
            .Which.Should().Match<Fila>(f => f.TrabajadorOrigenId == _deOtroTec && f.CentroId == _centroOtroTec);
        delOtro.Should().NotContain(f => f.TrabajadorOrigenId == _deSubcontrata,
            "el contrato del Centro norte está vinculado al Tenant TEC, no al de origen del Trabajador");

        // La conexión puede escribir app.tenant_id, pero no firmar el contexto: el Tenant TEC sale del token.
        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec, Desde, Hasta, $"SET LOCAL app.tenant_id = '{_tec.Id}';"))
            .Should().NotContain(f => f.TrabajadorOrigenId == _luis);
    }

    [Fact]
    public async Task Sin_contexto_firmado_o_sin_usuario_lanza_42501_tambien_con_el_rango_vacio()
    {
        foreach (var firmar in new Func<NpgsqlConnection, NpgsqlTransaction, Task>[]
                 {
                     (_, _) => Task.CompletedTask,
                     (conexion, transaccion) => ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tec.Id, local: true, transaccion: transaccion),
                 })
        {
            foreach (var consulta in new[] { "SELECT * FROM public.app_inbound_tec_ingresos(@desde, @hasta);", "SELECT * FROM public.app_inbound_tec_ingresos(NULL, NULL);" })
            {
                await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
                await conexion.OpenAsync();
                await using var transaccion = await conexion.BeginTransactionAsync();
                await firmar(conexion, transaccion);
                await using var comando = new NpgsqlCommand(consulta, conexion, transaccion);
                comando.Parameters.AddWithValue("desde", Desde);
                comando.Parameters.AddWithValue("hasta", Hasta);

                var excepcion = await Assert.ThrowsAsync<PostgresException>(() => comando.ExecuteNonQueryAsync());

                excepcion.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "«sin contexto» no es «sin ingresos»");
            }
        }
    }

    [Fact]
    public async Task Ninguna_columna_del_resultado_identifica_a_una_persona_del_Tenant_TCE_ni_da_el_veredicto()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            $"""
            SELECT a.nombre
              FROM pg_proc p, unnest(p.proargnames, p.proargmodes) WITH ORDINALITY AS a(nombre, modo, orden)
             WHERE p.oid = '{Funcion}'::regprocedure AND a.modo = 't'
             ORDER BY a.orden;
            """, conexion);
        var columnas = new List<string>();
        await using (var lector = await comando.ExecuteReaderAsync())
        {
            while (await lector.ReadAsync())
                columnas.Add(lector.GetString(0));
        }

        columnas.Should().Equal("TenantTceId", "TenantTceNombre", "CentroId", "CentroNombre", "TrabajadorOrigenId", "EntradaUtc",
            "MedioEntrada", "SalidaUtc", "MedioSalida");
        columnas.Should().NotContain(c => c.Contains("Usuario", StringComparison.OrdinalIgnoreCase)
                                          || c.Contains("Registrado", StringComparison.OrdinalIgnoreCase)
                                          || c.Contains("Punto", StringComparison.OrdinalIgnoreCase)
                                          || c.Contains("Veredicto", StringComparison.OrdinalIgnoreCase)
                                          || c.Contains("Sujeto", StringComparison.OrdinalIgnoreCase),
            "P-4: ni quién registró, ni con qué punto de acceso, ni el veredicto, ni la instantánea del sujeto");
    }

    [Fact]
    public async Task Es_SECURITY_DEFINER_con_search_path_fijo_y_solo_la_ejecuta_el_runtime()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand($"""
            SELECT p.prosecdef, p.proconfig, p.provolatile::text, pg_get_function_identity_arguments(p.oid),
                   p.proowner = (SELECT c.relowner FROM pg_class c WHERE c.oid = 'public."RegistrosAcceso"'::regclass),
                   COALESCE((SELECT bool_or(a.grantee = 0) FROM aclexplode(p.proacl) a), true),
                   has_function_privilege('cae_app_runtime', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_soporte', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_aprovisionamiento', p.oid, 'EXECUTE')
            FROM pg_proc p WHERE p.oid = '{Funcion}'::regprocedure;
            """, conexion);

        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        lector.GetBoolean(0).Should().BeTrue("sin SECURITY DEFINER no leería nada del Tenant TCE");
        lector.GetFieldValue<string[]>(1).Should().Equal(["search_path=pg_catalog, pg_temp"]);
        lector.GetString(2).Should().Be("v", "lee clock_timestamp() en el gate de la línea Inbound");
        lector.GetString(3).Should().Be("p_desde date, p_hasta date", "solo el rango: ningún parámetro elige el Tenant TEC");
        lector.GetBoolean(4).Should().BeTrue("lee con el propietario de las tablas");
        lector.GetBoolean(5).Should().BeFalse("PUBLIC no la ejecuta");
        lector.GetBoolean(6).Should().BeTrue();
        lector.GetBoolean(7).Should().BeFalse("Soporte TALVEG no lee los ingresos de un Tenant TEC");
        lector.GetBoolean(8).Should().BeFalse();
    }

    [Fact]
    public async Task El_lector_de_Infrastructure_pasa_el_rango_y_traduce_las_filas_de_la_funcion()
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tec.Id, tenantOrigenId: _tec.Id, usuarioId: _usuarioTec,
            local: true, transaccion: transaccion);
        var tenant = new TenantActualAmbiental { TenantId = _tec.Id };
        await using var contexto = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(conexion).Options, new EphemeralDataProtectionProvider(), tenant);
        await contexto.Database.UseTransactionAsync(transaccion);

        var ingresos = await new LectorIngresosTecEnBase(contexto).IngresosAsync(Desde, Hasta);

        ingresos.Should().HaveCount(4, "tres en el Centro norte y una en el sur");
        ingresos.Select(i => i.EntradaUtc).Should().BeInDescendingOrder();
        var conSalida = ingresos.Single(i => i.EntradaUtc == _entradaConSalida);
        conSalida.Should().Be(new IngresoTecFilaDto(_tce.Id, _tce.Nombre, _centroNorte, "Nave logística norte", _luis,
            _entradaConSalida, MedioRegistroAcceso.PorteriaWeb, _salida, MedioRegistroAcceso.LectorTercero));
        conSalida.EntradaUtc.Kind.Should().Be(DateTimeKind.Utc);
        ingresos.Single(i => i.EntradaUtc == _entradaSinSalida).Should().Match<IngresoTecFilaDto>(i => i.SalidaUtc == null && i.MedioSalida == null);
    }

    private sealed record Fila(
        Guid TenantTceId, string TenantTceNombre, Guid CentroId, string CentroNombre, Guid TrabajadorOrigenId, DateTime EntradaUtc,
        string MedioEntrada, DateTime? SalidaUtc, string? MedioSalida);

    private async Task<List<Fila>> LeerComoRuntimeAsync(Guid tenant, Guid usuario, DateOnly desde, DateOnly hasta, string? antes = null)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: usuario,
            local: true, transaccion: transaccion);

        await using (var identidad = new NpgsqlCommand("SELECT session_user::text || '/' || current_user::text;", conexion, transaccion))
            ((string)(await identidad.ExecuteScalarAsync())!).Should().Be("cae_app_runtime/cae_app_runtime");
        if (antes is not null)
        {
            await using var previo = new NpgsqlCommand(antes, conexion, transaccion);
            await previo.ExecuteNonQueryAsync();
        }

        await using var comando = new NpgsqlCommand("SELECT * FROM public.app_inbound_tec_ingresos(@desde, @hasta);", conexion, transaccion);
        comando.Parameters.AddWithValue("desde", desde);
        comando.Parameters.AddWithValue("hasta", hasta);
        var filas = new List<Fila>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
        {
            filas.Add(new Fila(
                lector.GetGuid(0), lector.GetString(1), lector.GetGuid(2), lector.GetString(3), lector.GetGuid(4),
                lector.GetFieldValue<DateTime>(5), lector.GetString(6),
                lector.IsDBNull(7) ? null : lector.GetFieldValue<DateTime>(7), lector.IsDBNull(8) ? null : lector.GetString(8)));
        }

        return filas;
    }

    private Task<long> EntradasAsync(Guid centro) => ContarAsync(
        """SELECT count(*) FROM public."RegistrosAcceso" WHERE "CentroId" = @centro AND "TenantOrigenId" = @origen;""", centro, _tec.Id);

    private Task<long> EntradasDeOrigenAsync(Guid origen, Guid centro) => ContarAsync(
        """SELECT count(*) FROM public."RegistrosAcceso" WHERE "CentroId" = @centro AND "TenantOrigenId" = @origen;""", centro, origen);

    private async Task<long> RegistrosAsync(Guid centro, string tipo)
    {
        // Identidad propietaria: ve las filas sin la RLS. Del Trabajador del Tenant TEC, por cualquier contrato.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """
            SELECT count(*) FROM public."RegistrosAcceso"
             WHERE "CentroId" = @centro AND "TenantOrigenId" = @origen AND "TrabajadorOrigenId" = @trabajador AND "Tipo" = @tipo;
            """, conexion);
        comando.Parameters.AddWithValue("centro", centro);
        comando.Parameters.AddWithValue("origen", _tec.Id);
        comando.Parameters.AddWithValue("trabajador", _luis);
        comando.Parameters.AddWithValue("tipo", tipo);
        return (long)(await comando.ExecuteScalarAsync())!;
    }

    private async Task<long> ContarAsync(string sql, Guid centro, Guid origen)
    {
        // Identidad propietaria: ve las filas sin la RLS.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        comando.Parameters.AddWithValue("centro", centro);
        comando.Parameters.AddWithValue("origen", origen);
        return (long)(await comando.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// Una fila de la bitácora tal como la deja la base. Las salidas van por <see cref="RegistroAcceso.RegistrarSalida"/> (AF-06b
    /// prohíbe crearlas con <see cref="RegistroAcceso.Registrar"/>) sobre una entrada plantilla del contrato pedido, que no se
    /// guarda: así se siembran también las que la portería no produce pero un dispositivo sin conexión o un lector de tercero
    /// pueden dejar (dos salidas seguidas, una salida por el contrato de otro Tenant TEC principal), que son las que fija la función.
    /// </summary>
    private RegistroAcceso Registro(
        TipoRegistroAcceso tipo, ContratoAcceso contrato, RegistroAcceso.Sujeto sujeto, DateTime ocurrido,
        MedioRegistroAcceso medio = MedioRegistroAcceso.PorteriaWeb)
    {
        var porUsuario = medio == MedioRegistroAcceso.LectorTercero ? (Guid?)null : _porteroTce;
        var porPunto = medio == MedioRegistroAcceso.LectorTercero ? Guid.NewGuid() : (Guid?)null;
        var lugar = new RegistroAcceso.LugarRegistroAcceso(contrato.CentroId, contrato.Id, contrato.EmpresaContratistaId);
        if (tipo != TipoRegistroAcceso.Salida)
            return RegistroAcceso.Registrar(tipo, medio, lugar, sujeto, VeredictoRegistroAcceso.Autorizado, ocurrido, ocurrido,
                porUsuario, porPunto, Guid.NewGuid());

        var plantilla = RegistroAcceso.Registrar(TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, lugar, sujeto,
            VeredictoRegistroAcceso.Autorizado, ocurrido, ocurrido, _porteroTce, null, Guid.NewGuid());
        return RegistroAcceso.RegistrarSalida(plantilla, medio, sujeto, VeredictoRegistroAcceso.Autorizado, ocurrido, ocurrido,
            porUsuario, porPunto, Guid.NewGuid());
    }

    private static readonly string[] Dnis = ["12345678Z", "00000000T", "00000001R"];

    private async Task<Guid[]> TrabajadoresAsync(Guid tenant, params string[] nombres)
    {
        await using var contexto = Contexto(tenant);
        var propia = new Empresa("Empresa propia del Tenant TEC", "B10380194");
        contexto.Empresas.Add(propia);
        await contexto.SaveChangesAsync();
        var trabajadores = nombres.Select((nombre, i) => Trabajador.DeEmpresa(propia.Id, nombre, "Prueba", Dnis[i])).ToArray();
        contexto.Trabajadores.AddRange(trabajadores);
        await contexto.SaveChangesAsync();
        return trabajadores.Select(t => t.Id).ToArray();
    }

    private CredencialAcceso Emitir(Guid tenantOrigen, Guid trabajador) =>
        CredencialAcceso.Emitir(new CredencialAcceso.Sujeto(tenantOrigen, trabajador, "Trabajador ficticio", "00000000T"),
            _porteroTce, DateTime.UtcNow.AddDays(-20), serieAnterior: null);

    private static ProductoContratado LineaInbound() => ProductoContratado.Contratar(LineaProductoContratado.Inbound,
        "cus_PagadorDeltaSur", TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);

    private CaeManagerDbContext Contexto(Guid tenantId)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new(opciones, new EphemeralDataProtectionProvider(), tenant);
    }
}
