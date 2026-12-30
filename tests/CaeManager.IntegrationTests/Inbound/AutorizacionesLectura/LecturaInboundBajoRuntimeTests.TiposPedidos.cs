using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Un Documento del Tenant TEC se lista y se abre por un contrato de acceso solo si ese contrato pide hoy su tipo a su sujeto, o
/// uno al que es equivalente activo. Que la regla de «pedido» de la base es la de la aptitud, capa a capa, lo prueba
/// <see cref="RequerimientosTecParidadConResolucionPorCapasTests"/>. Mata: quitar el filtro de
/// <c>app_inbound_documentos_del_contrato</c>; quitar la rama de equivalencias de <c>app_inbound_tipos_pedidos_del_contrato</c>.
/// </summary>
public partial class LecturaInboundBajoRuntimeTests
{
    // Una lectura nueva cada vez, con el runtime y el contexto firmado de la Gestora CAE del Tenant TCE.
    private async Task<(bool SeLista, bool SeAbre)> LeerAsync(ContratoAcceso contrato, Guid documento)
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(contexto);
        var lista = (await lector.DocumentosAutorizadosAsync(contrato.Id)).Any(d => d.DocumentoId == documento);
        return (lista, await lector.ArchivoAutorizadoAsync(contrato.Id, documento) is not null);
    }

    private static readonly (bool, bool) SeLee = (true, true);
    private static readonly (bool, bool) NoSeLee = (false, false);

    private async Task EnElTenantTceAsync(Func<CaeManagerDbContext, Task> cambio)
    {
        await using var contexto = Contexto(_lector.Id);
        await cambio(contexto);
        await contexto.SaveChangesAsync();
    }

    private Task<TipoDocumento> TipoPropioAsync(CaeManagerDbContext tce, PedidosDelCentroDePrueba.Tipo tipo) =>
        tce.TiposDocumento.SingleAsync(t => t.Nombre == tipo.Nombre && !t.Archivado);

    private async Task DejarDePedirAsync(PedidosDelCentroDePrueba.Tipo tipo) => await EnElTenantTceAsync(async tce =>
    {
        var id = (await TipoPropioAsync(tce, tipo)).Id;
        var plantilla = await tce.PlantillasRequisitos.Include(p => p.Requisitos)
            .SingleAsync(p => p.CentroId == _vigente.CentroId && p.Activa);
        plantilla.RetirarRequisito(plantilla.Requisitos.Single(r => r.TipoDocumentoId == id && r.Activo).Id);
    });

    private static AjusteRequisitoContrato Incluir(ContratoAcceso contrato, TipoDocumento tipo, Guid usuario, DateOnly desde, DateOnly hoy,
        DateOnly? hasta = null) =>
        AjusteRequisitoContrato.Incluir(contrato.Id, tipo, new AtributosInclusionRequisito(ModoVigenciaRequisito.LaPoneElDocumento,
            null, null, false, TiposContratacion.Todos, false, null, AmbitoDocumentoRequisito.GeneralTec),
            "Exigencia del contrato", usuario, desde, hasta, hoy);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_tipo_que_nadie_pide_ni_se_lista_ni_se_abre_ni_deja_traza_de_apertura(bool deEmpresa)
    {
        var (documento, otro) = deEmpresa ? (_deEmpresa, _deTrabajador) : (_deTrabajador, _deEmpresa);
        (await LeerAsync(_vigente, documento)).Should().Be(SeLee, "control: con el tipo pedido, se lista y se abre");
        async Task<int> AperturasAsync() => (await AccesosEnElTenantPropietarioAsync())
            .Count(a => a.Tipo == TipoAccesoLecturaInbound.Apertura && a.DocumentoId == documento);
        (await AperturasAsync()).Should().Be(1, "control: la apertura servida deja su traza");

        await DejarDePedirAsync(deEmpresa ? PedidosDelCentroDePrueba.Seguro : PedidosDelCentroDePrueba.Formacion);

        (await LeerAsync(_vigente, documento)).Should().Be(NoSeLee);
        (await LeerAsync(_vigente, documento)).Should().Be(await LeerAsync(_vigente, Guid.NewGuid()),
            "la respuesta es la de un Documento que no existe");
        (await AperturasAsync()).Should().Be(1);
        (await LeerAsync(_vigente, otro)).Should().Be(SeLee, "el tipo que se sigue pidiendo no cambia");
    }

    [Theory]
    [InlineData("retirar la equivalencia")]
    [InlineData("archivar el tipo equivalente")]
    [InlineData("archivar el tipo pedido")]
    public async Task Un_equivalente_se_lee_mientras_la_equivalencia_y_sus_dos_tipos_siguen_activos(string cambio)
    {
        Guid requisitoId = default, pedidoId = default;
        await EnElTenantTceAsync(async tce =>
        {
            await PedidosDelCentroDePrueba.RetirarAsync(tce, _vigente.CentroId);
            var pedido = new TipoDocumento("Formación de acceso al Centro", null, false, 9, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            tce.TiposDocumento.Add(pedido);
            var plantilla = PlantillaRequisitos.ParaCentro(_vigente.CentroId);
            var requisito = plantilla.AnadirRequisito(pedido, requisitoBase: null, PedidosDelCentroDePrueba.SinBloquear);
            tce.PlantillasRequisitos.Add(plantilla);
            (requisitoId, pedidoId) = (requisito.Id, pedido.Id);
        });
        (await LeerAsync(_vigente, _deTrabajador)).Should().Be(NoSeLee, "control: sin equivalencia, nadie pide «Formación PRL»");

        await EnElTenantTceAsync(async tce => tce.EquivalenciasDocumentales.Add(EquivalenciaDocumental.Crear(
            await TipoPropioAsync(tce, PedidosDelCentroDePrueba.Formacion),
            await tce.Set<RequisitoPlantilla>().SingleAsync(r => r.Id == requisitoId))));
        (await LeerAsync(_vigente, _deTrabajador)).Should().Be(SeLee);

        await EnElTenantTceAsync(async tce =>
        {
            if (cambio == "retirar la equivalencia")
                (await tce.EquivalenciasDocumentales.SingleAsync(e => e.RequisitoId == requisitoId)).Retirar();
            else if (cambio == "archivar el tipo equivalente")
                (await TipoPropioAsync(tce, PedidosDelCentroDePrueba.Formacion)).Archivar(null);
            else
                (await tce.TiposDocumento.SingleAsync(t => t.Id == pedidoId)).Archivar(null);
        });
        (await LeerAsync(_vigente, _deTrabajador)).Should().Be(NoSeLee, "la siguiente consulta ya no lo lee");
    }

    [Fact]
    public async Task Un_tipo_pedido_solo_en_un_contrato_no_se_lee_por_otro_del_mismo_Tenant_y_Centro()
    {
        await EnElTenantTceAsync(async tce =>
        {
            await PedidosDelCentroDePrueba.RetirarAsync(tce, _vigente.CentroId);
            tce.AjustesRequisitoContrato.Add(Incluir(_sinAutorizacion,
                await TipoPropioAsync(tce, PedidosDelCentroDePrueba.Seguro), _usuarioLector, _hoy, _hoy));
        });

        (await LeerAsync(_sinAutorizacion, _deEmpresa)).Should().Be(SeLee, "ese contrato lo incluye");
        (await LeerAsync(_vigente, _deEmpresa)).Should().Be(NoSeLee);
    }

    [Theory]
    [InlineData(1, null, false)]
    [InlineData(0, null, true)]
    [InlineData(-10, 0, true)]
    [InlineData(-10, -1, false)]
    public async Task Un_requisito_incluido_en_el_contrato_da_lectura_desde_su_primer_dia_hasta_el_ultimo(int desde, int? hasta, bool seLee)
    {
        await EnElTenantTceAsync(async tce =>
        {
            await PedidosDelCentroDePrueba.RetirarAsync(tce, _vigente.CentroId);
            tce.AjustesRequisitoContrato.Add(Incluir(_vigente,
                await TipoPropioAsync(tce, PedidosDelCentroDePrueba.Formacion), _usuarioLector, _hoy.AddDays(desde),
                _hoy.AddDays(Math.Min(desde, 0)), hasta is { } dias ? _hoy.AddDays(dias) : null));
        });

        (await LeerAsync(_vigente, _deTrabajador)).Should().Be(seLee ? SeLee : NoSeLee);
    }

    [Fact]
    public async Task Un_No_aplica_de_un_Trabajador_oculta_ese_tipo_solo_para_el()
    {
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            var luis = (await tec.Documentos.SingleAsync(d => d.Id == _deTrabajadorFuera)).TrabajadorId!.Value;
            tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _lector.Id, _vigente.Id, _vigente.CentroId, luis, _usuarioContratista, DateTime.UtcNow));
            await tec.SaveChangesAsync();
        }
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id);
        (await LeerAsync(_vigente, _deTrabajador)).Should().Be(SeLee, "control: Ana, sin «No aplica»");
        (await LeerAsync(_vigente, _deTrabajadorFuera)).Should().Be(SeLee, "control: Luis, ya asignado");

        await MarcarNoAplicaAsync(PedidosDelCentroDePrueba.Formacion, _ana);

        (await LeerAsync(_vigente, _deTrabajador)).Should().Be(NoSeLee);
        (await LeerAsync(_vigente, _deTrabajadorFuera)).Should().Be(SeLee);
    }

    [Fact]
    public async Task Un_No_aplica_de_todo_el_contrato_oculta_el_tipo_en_ese_contrato_y_no_en_otro()
    {
        await MarcarNoAplicaAsync(PedidosDelCentroDePrueba.Seguro, null);

        (await LeerAsync(_vigente, _deEmpresa)).Should().Be(NoSeLee);
        (await LeerAsync(_sinAutorizacion, _deEmpresa)).Should().Be(SeLee);
    }

    private Task MarcarNoAplicaAsync(PedidosDelCentroDePrueba.Tipo tipo, Guid? sujeto) => EnElTenantTceAsync(async tce =>
    {
        var id = (await TipoPropioAsync(tce, tipo)).Id;
        var respaldo = Documento.DeEmpresa(_vigente.ClienteEmpresarialId,
            (await TipoPropioAsync(tce, PedidosDelCentroDePrueba.Seguro)).Id, _hoy, VigenciaDocumento.NoCaduca, "x/respaldo.pdf");
        tce.Documentos.Add(respaldo);
        await tce.SaveChangesAsync();
        var requisito = await tce.Set<RequisitoPlantilla>().SingleAsync(r => r.TipoDocumentoId == id && r.Activo);
        tce.ExcepcionesRequisito.Add(ExcepcionRequisito.Marcar(_vigente.Id, requisito, sujeto, "No hace ese trabajo", "Marta Gil",
            "Coordinadora", respaldo.Id, _usuarioLector, _hoy, null, _hoy));
    });

    [Fact]
    public async Task El_nombre_se_cruza_sin_mayusculas_ni_espacios_de_los_extremos()
    {
        // El dominio recorta el nombre al crear el tipo: solo la identidad propietaria puede dejarlo con espacios.
        await using (var propietario = new NpgsqlConnection(_cadena))
        {
            await propietario.OpenAsync();
            await using var orden = new NpgsqlCommand(
                """UPDATE public."TiposDocumento" SET "Nombre" = '  FORMACIóN prl ' WHERE "TenantId" = @tenant AND "Nombre" = 'Formación PRL'""",
                propietario);
            orden.Parameters.AddWithValue("tenant", _contratista.Id);
            (await orden.ExecuteNonQueryAsync()).Should().Be(1);
        }

        (await LeerAsync(_vigente, _deTrabajador)).Should().Be(SeLee);
    }

    [Fact]
    public async Task La_cola_puede_quedar_vacia_aunque_el_Tenant_TEC_guarde_otros_Documentos()
    {
        var cartera = new AlcanceDatosServiceFalso(clienteIds: [_vigente.ClienteEmpresarialId]);
        (await ColaDeLaMuestraAsync([_vigente.Id], cartera)).Should().NotBeEmpty("control: con los tipos pedidos hay trabajo");

        await EnElTenantTceAsync(tce => PedidosDelCentroDePrueba.RetirarAsync(tce, _vigente.CentroId));

        (await ColaDeLaMuestraAsync([_vigente.Id], cartera)).Should().BeEmpty();
    }

    [Fact]
    public async Task La_migracion_se_deshace_sin_dejar_nada_y_se_vuelve_a_aplicar_igual()
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        async Task<string> LeerTextoAsync(string sql)
        {
            await using var orden = new NpgsqlCommand(sql, propietario);
            return (string)(await orden.ExecuteScalarAsync())!;
        }
        Task<string> FuncionAsync() =>
            LeerTextoAsync("SELECT pg_get_functiondef('public.app_inbound_documentos_del_contrato(uuid, uuid, uuid, uuid)'::regprocedure)");
        Task<string> AuxiliaresAsync() => LeerTextoAsync("""
            SELECT count(*)::text FROM pg_proc
             WHERE proname IN ('app_inbound_tipos_pedidos_del_contrato', 'app_inbound_certificado_aptitud_sin_pedir')
            """);
        async Task EjecutarAsync(IEnumerable<Microsoft.EntityFrameworkCore.Migrations.Operations.MigrationOperation> operaciones)
        {
            foreach (var operacion in operaciones.Cast<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
            {
                await using var orden = new NpgsqlCommand(operacion.Sql, propietario);
                await orden.ExecuteNonQueryAsync();
            }
        }
        var migracion = new CaeManager.Migrations.PostgreSQL.Migrations.AcotaLecturaInboundATiposPedidos();
        await CertificadoPosteriorDePrueba.PrepararAsync(_cadena, habilitar: false);
        var contextual = await FuncionAsync();
        await using (var revertir = new NpgsqlCommand(CertificadoPosteriorInbound.Revertir, propietario))
            await revertir.ExecuteNonQueryAsync();
        var aplicada = await FuncionAsync();
        aplicada.Should().Contain("app_inbound_certificado_aptitud_sin_pedir()");
        (await AuxiliaresAsync()).Should().Be("2");

        await EjecutarAsync(migracion.DownOperations);
        var deshecha = await FuncionAsync();
        deshecha.Should().NotContain("app_inbound_tipos_pedidos").And.NotContain("sin_pedir")
            .And.Contain("para_otro", "el filtro de los PDF generados es de otra migración y sigue");
        (await AuxiliaresAsync()).Should().Be("0");

        await EjecutarAsync(migracion.UpOperations);
        (await FuncionAsync()).Should().Be(aplicada);
        (await AuxiliaresAsync()).Should().Be("2");
        await using (var aplicar = new NpgsqlCommand(CertificadoPosteriorInbound.Aplicar, propietario))
            await aplicar.ExecuteNonQueryAsync();
        (await FuncionAsync()).Should().Be(contextual);
        (await AuxiliaresAsync()).Should().Be("2");
    }

    [Fact]
    public async Task Con_dos_Clientes_empresariales_autorizados_cada_Centro_solo_recibe_sus_originales()
    {
        await AdmitirEspecificosAsync();
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            tec.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(_otroLector.Id, _usuarioContratista, DateTime.UtcNow));
            tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _otroLector.Id, _deOtroLector.Id, _deOtroLector.CentroId, _ana, _usuarioContratista, DateTime.UtcNow));
            await tec.SaveChangesAsync();
        }
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id);

        var primero = await SubirEspecificoAsync(new(_lector.Id, _vigente.CentroId));
        var segundo = await SubirEspecificoAsync(new(_otroLector.Id, _deOtroLector.CentroId));
        var cruzado = await SubirEspecificoAsync(new(_lector.Id, _deOtroLector.CentroId));
        var delSegundoTenant = await SubirEspecificoAsync(new(_otroLector.Id));

        async Task ComprobarAsync(Guid tenant, Guid usuario, Guid contrato, params Guid[] permitidos)
        {
            await using var contexto = Contexto(tenant, usuario);
            var lector = new LectorDocumentosInboundEnBase(contexto);
            var ids = (await lector.DocumentosAutorizadosAsync(contrato)).Select(d => d.DocumentoId).ToHashSet();
            foreach (var id in new[] { _deTrabajador, primero, segundo, cruzado, delSegundoTenant })
            {
                ids.Contains(id).Should().Be(permitidos.Contains(id));
                (await lector.ArchivoAutorizadoAsync(contrato, id) is not null).Should().Be(permitidos.Contains(id));
            }
        }

        await ComprobarAsync(_lector.Id, _usuarioLector, _vigente.Id, _deTrabajador, primero);
        await ComprobarAsync(_otroLector.Id, _usuarioOtroLector, _deOtroLector.Id, _deTrabajador, segundo, delSegundoTenant);

        await DejarDePedirAsync(PedidosDelCentroDePrueba.Formacion);
        await ComprobarAsync(_lector.Id, _usuarioLector, _vigente.Id);
        await ComprobarAsync(_otroLector.Id, _usuarioOtroLector, _deOtroLector.Id, _deTrabajador, segundo, delSegundoTenant);

        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            var consentimiento = await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
            consentimiento.Revocar(_usuarioContratista, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }
        await ComprobarAsync(_otroLector.Id, _usuarioOtroLector, _deOtroLector.Id);
    }

    [Fact]
    public async Task Documentos_del_contrato_en_el_esquema_final()
    {
        // InitializeAsync aplica todas las migraciones. La identidad propietaria de la base de pruebas
        // consulta directamente la función interna y solo recoge los identificadores.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var consulta = new NpgsqlCommand("""
            SELECT ARRAY(
                SELECT public.app_inbound_documentos_del_contrato(@tec, @tce, @contrato, @centro)
            )
            """, conexion);
        consulta.Parameters.AddWithValue("tec", _contratista.Id);
        consulta.Parameters.AddWithValue("tce", _lector.Id);
        consulta.Parameters.AddWithValue("contrato", _vigente.Id);
        consulta.Parameters.AddWithValue("centro", _vigente.CentroId);

        async Task<Guid[]> DocumentosAsync() => (Guid[])(await consulta.ExecuteScalarAsync())!;

        (await DocumentosAsync()).Should().BeEquivalentTo([_deEmpresa, _deTrabajador]);

        await DejarDePedirAsync(PedidosDelCentroDePrueba.Seguro);
        (await DocumentosAsync()).Should().Equal(_deTrabajador);

        await DejarDePedirAsync(PedidosDelCentroDePrueba.Formacion);
        (await DocumentosAsync()).Should().BeEmpty();
    }
}
