using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Lo que la <c>_v4</c> añade a la <c>_v3</c>: qué niveles del contrato cubre cada evidencia por una equivalencia que el
/// Tenant TCE declara, y si la evidencia va reservada por ser de salud y estar Aceptada.
/// </summary>
public partial class VeredictosTecBajoRuntimeTests
{
    private const string ConEquivalencias = "public.app_inbound_tec_veredictos_v4()";

    private const string ColumnasComunes = """
        "ContratoAccesoId", "DocumentoOrigenId", "TipoDocumentoId", "Estado", "CausaRechazo", "MotivoRechazo", "FechaVeredictoUtc",
        "FechaEmision", "FechaVencimiento", "TipoTceAdmiteTolerancia", "Revisiones", "DocumentoAnteriorId", "TipoPropioBajaId",
        "TrabajadorBajaId", "EmpresaBajaId", "CreadoBajaEnUtc"
        """;

    private static readonly AtributosRequisito DelNivel = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, false, null, DestinatarioRequisito.Todos,
        TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);

    private sealed record Cobertura(string Estado, string? Causa, string? Motivo, DateOnly? Emision, DateOnly? Vencimiento,
        string? Revisiones, Guid[] Requisitos, bool Reservada);

    [Fact]
    public async Task Sin_equivalencias_la_v4_da_las_filas_de_la_v3_y_ningun_nivel()
    {
        (await DiferenciasConLaV3Async()).Should().Be(0);
        var filas = await CoberturasAsync(_tec.Id, _usuarioTec);
        filas.Should().HaveCount(Legibles);
        filas.Values.Should().OnlyContain(f => f.Requisitos.Length == 0 && !f.Reservada);
    }

    [Fact]
    public async Task Cada_evidencia_lleva_solo_los_niveles_de_su_contrato_que_su_tipo_cubre_por_equivalencia()
    {
        var nivel = await DeclararEquivalenciasAsync();

        (await DiferenciasConLaV3Async()).Should().Be(0, "las equivalencias no cambian las columnas comunes");
        var filas = await CoberturasAsync(_tec.Id, _usuarioTec);
        foreach (var documento in new[] { _docAceptado, _docRechazado, _docIncompleto, _docRevalidado })
        {
            // El nivel del Cliente empresarial pide el mismo tipo, pero la equivalencia solo está declarada en el del Centro.
            filas[documento].Requisitos.Should().Equal(nivel.DelCentro);
            filas[documento].Reservada.Should().BeFalse();
        }
        filas[_docEmpresa].Requisitos.Should().BeEmpty("el nivel se pide al Trabajador y el documento es de la Empresa");
        filas[_docEmpresa].Reservada.Should().BeFalse();
    }

    [Fact]
    public async Task Una_evidencia_de_salud_Rechazada_lleva_su_nivel_y_una_Aceptada_va_reservada_sin_decir_cual()
    {
        var nivel = await DeclararEquivalenciasAsync();
        var aceptadas = new Dictionary<string, Guid>();
        await using (var tce = Contexto(_tce.Id))
        {
            var asignado = await TrabajadorAsignadoAsync(tce);
            // El certificado sin conclusión es histórico. Al leerlo, su tipo ya exige
            // transcribir la conclusión. Las aptitudes que nacieron con ella siguen ocultas.
            var certificado = await tce.TiposDocumento.SingleAsync(t => t.Nombre == TipoDocumento.NombreCertificadoAptitud);
            var informe = await tce.TiposDocumento.SingleAsync(t => t.Nombre == "Informe de vigilancia de la salud");
            certificado.EstablecerSoloConclusionAptitud(false);
            await tce.SaveChangesAsync();
            foreach (var tipo in new[] { certificado, informe })
            {
                var evidencia = Evidencia(_activo, _tec.Id, tipo.Id, asignado);
                tce.EvidenciasInbound.Add(evidencia);
                aceptadas[tipo.Nombre] = evidencia.DocumentoOrigenId;
            }
            await tce.SaveChangesAsync();
            certificado.EstablecerSoloConclusionAptitud(true);
            await tce.SaveChangesAsync();

            // Con la marca vigente, otra alta igual debe fallar por el disparador del tipo.
            tce.EvidenciasInbound.Add(Evidencia(_activo, _tec.Id, certificado.Id, asignado));
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => tce.SaveChangesAsync());
            var rechazo = Assert.IsType<PostgresException>(error.InnerException);
            rechazo.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            rechazo.MessageText.Should().Contain("lleva la conclusión transcrita");
        }

        var filas = await CoberturasAsync(_tec.Id, _usuarioTec);

        foreach (var (caso, documento) in _deSalud)
            filas[documento].Should().BeEquivalentTo(
                new Cobertura("Rechazada", null, null, null, null, null, [nivel.DelCentro], false), caso);
        foreach (var (caso, documento) in aceptadas)
        {
            filas[documento].Requisitos.Should().BeEmpty(caso);
            filas[documento].Reservada.Should().BeTrue(caso);
            filas[documento].Revisiones.Should().BeNull(caso);
        }
        // La que llegó como solo conclusión y está Aceptada no da fila, con «Apto» ni con «No apto»: tampoco dice que existe.
        filas.Keys.Should().NotContain([_excluidos["aptitud Aceptada con No apto"], _excluidos["aptitud Aceptada con Apto"]]);
        filas.Keys.Should().NotContain([_excluidos["tipo de solo conclusión"], _excluidos["tipo de solo conclusión con Apto"],
            _excluidos["llegó como solo conclusión"]], "una conclusión rechazada también queda oculta");
    }

    [Theory]
    [InlineData("equivalencia retirada")]
    [InlineData("tipo pedido archivado")]
    [InlineData("tipo equivalente archivado")]
    public async Task Al_dejar_de_valer_la_equivalencia_el_nivel_desaparece_en_la_siguiente_lectura(string caso)
    {
        var nivel = await DeclararEquivalenciasAsync();
        (await CoberturasAsync(_tec.Id, _usuarioTec))[_docAceptado].Requisitos.Should().Equal([nivel.DelCentro], "control de partida");

        await using (var tce = Contexto(_tce.Id))
        {
            if (caso == "equivalencia retirada")
                (await tce.EquivalenciasDocumentales.SingleAsync(e => e.TipoDocumentoId == _formacion)).Retirar();
            else
            {
                var id = caso == "tipo pedido archivado" ? nivel.TipoPedido : _formacion;
                (await tce.TiposDocumento.SingleAsync(t => t.Id == id)).Archivar(null);
            }
            await tce.SaveChangesAsync();
        }

        var fila = (await CoberturasAsync(_tec.Id, _usuarioTec))[_docAceptado];
        fila.Requisitos.Should().BeEmpty(caso);
        fila.Reservada.Should().BeFalse(caso);
    }

    [Fact]
    public async Task Un_No_aplica_del_Trabajador_quita_el_nivel_solo_a_ese_Trabajador()
    {
        var nivel = await DeclararEquivalenciasAsync();
        // El segundo Trabajador: su asignación pendiente se confirma aquí, y su evidencia pasa a leerse.
        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _tec.Id)).Should().Be(1);
        var delOtro = _excluidos["asignación pendiente de confirmar"];
        var antes = await CoberturasAsync(_tec.Id, _usuarioTec);
        antes[_docAceptado].Requisitos.Should().Equal([nivel.DelCentro], "sin «No aplica», el nivel sale para todos");
        antes[delOtro].Requisitos.Should().Equal(nivel.DelCentro);

        await using (var tce = Contexto(_tce.Id))
        {
            var cliente = await tce.ContratosAcceso.Where(c => c.Id == _activo).Select(c => c.ClienteEmpresarialId).SingleAsync();
            var tipoRespaldo = new TipoDocumento("Respaldo del No aplica", null, false, 9, AmbitoAplicacion.Empresa,
                sensibilidad: SensibilidadDocumental.SinDatosPersonales);
            tce.TiposDocumento.Add(tipoRespaldo);
            await tce.SaveChangesAsync();
            var respaldo = Documento.DeEmpresa(cliente, tipoRespaldo.Id, _hoy, VigenciaDocumento.NoCaduca, "respaldo.pdf");
            tce.Documentos.Add(respaldo);
            await tce.SaveChangesAsync();
            var requisito = await tce.RequisitosPlantilla.SingleAsync(r => r.Id == nivel.DelCentro);
            tce.ExcepcionesRequisito.Add(ExcepcionRequisito.Marcar(_activo, requisito, await TrabajadorAsignadoAsync(tce),
                "Visita sin trabajos", "Ana Ruiz", "Directora de PRL", respaldo.Id, _gestorTce, _hoy.AddDays(-2), null, _hoy.AddDays(-2)));
            await tce.SaveChangesAsync();
        }

        var despues = await CoberturasAsync(_tec.Id, _usuarioTec);
        despues[_docAceptado].Requisitos.Should().BeEmpty();
        despues[delOtro].Requisitos.Should().Equal(nivel.DelCentro);
    }

    [Fact]
    public async Task Una_equivalencia_solo_vale_en_los_contratos_de_su_Cliente_empresarial_y_de_su_Tenant_TCE()
    {
        // El mismo par de tipos en los tres contratos; solo el primer Cliente empresarial declara la equivalencia.
        var (conEquivalencia, nivel) = await NivelDeEmpresaAsync(_tce.Id, "B10380236", declarar: true);
        var (mismoTenant, _) = await NivelDeEmpresaAsync(_tce.Id, "B10380244", declarar: false);
        await using (var otroTce = Contexto(_tceSinLinea.Id))
        {
            otroTce.ProductosContratados.Add(LineaInbound());
            await otroTce.SaveChangesAsync();
        }
        var (otroTenant, _) = await NivelDeEmpresaAsync(_tceSinLinea.Id, "B10380251", declarar: false);

        var filas = await CoberturasAsync(_tec.Id, _usuarioTec);

        filas[conEquivalencia].Requisitos.Should().Equal(nivel);
        filas[mismoTenant].Requisitos.Should().BeEmpty("la equivalencia es de otro Cliente empresarial del mismo Tenant TCE");
        filas[otroTenant].Requisitos.Should().BeEmpty("la equivalencia es de otro Tenant TCE con tipos del mismo nombre");
        filas.Should().Contain(f => f.Key == _docAceptado && f.Value.Requisitos.Length == 0 && !f.Value.Reservada,
            "un tipo que ningún nivel pide ni acepta no cubre nada ni va reservado");
        (await CoberturasAsync(_otroTec.Id, _usuarioOtroTec)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_general_solo_conserva_la_aceptacion_si_se_decidio_cuando_ya_se_pedia_el_especifico(bool posterior)
    {
        await using var tce = Contexto(_tce.Id);
        var contrato = await tce.ContratosAcceso.SingleAsync(c => c.Id == _activo);
        var trabajador = await TrabajadorAsignadoAsync(tce);
        var tipo = await tce.TiposDocumento.SingleAsync(t => t.Id == _formacion);
        var plantilla = PlantillaRequisitos.ParaCentro(contrato.CentroId);
        var nivel = plantilla.AnadirRequisito(tipo, null, DelNivel with { AmbitoDocumento = AmbitoDocumentoRequisito.EspecificoCentro });
        tce.PlantillasRequisitos.Add(plantilla);
        await tce.SaveChangesAsync();

        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(_activo, _tec.Id, Guid.NewGuid(), Guid.NewGuid()), _formacion,
            new EvidenciaInbound.Sujeto(trabajador, "Persona de prueba", "00000000T"), _hoy, null, false, null,
            new EvidenciaInbound.ArchivoCopiado("general.pdf", HuellaFicticia), _gestorTce,
            nivel.CreadoEnUtc.AddSeconds(posterior ? 1 : -1));
        tce.EvidenciasInbound.Add(evidencia);
        await tce.SaveChangesAsync();
        await using var tec = Contexto(_tec.Id);
        var propio = new TipoDocumento(tipo.Nombre, null, false, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        tec.TiposDocumento.Add(propio);
        await tec.SaveChangesAsync();
        tec.Documentos.Add(Documento.DeTrabajador(trabajador, propio.Id, _hoy, VigenciaDocumento.NoCaduca,
            "original.pdf", idReservado: evidencia.DocumentoOrigenId));
        await tec.SaveChangesAsync();

        var niveles = await ComoRuntimeAsync(_tec.Id, _usuarioTec,
            $"SELECT \"DocumentoOrigenId\", \"GeneralesAdmitidos\" FROM {ConGenerales}", async lector =>
            {
                var filas = new Dictionary<Guid, Guid[]>();
                while (await lector.ReadAsync()) filas.Add(lector.GetGuid(0), lector.GetFieldValue<Guid[]>(1));
                return filas;
            });
        niveles[evidencia.DocumentoOrigenId].Should().Equal(posterior ? new[] { nivel.Id } : Array.Empty<Guid>());
        niveles[_docRechazado].Should().BeEmpty();
    }

    private async Task<(Guid DelCentro, Guid TipoPedido)> DeclararEquivalenciasAsync()
    {
        await using var tce = Contexto(_tce.Id);
        var contrato = await tce.ContratosAcceso.SingleAsync(c => c.Id == _activo);
        var pedido = new TipoDocumento("Formación homologada del puesto", null, false, 5, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        tce.TiposDocumento.Add(pedido);
        await tce.SaveChangesAsync();
        var delCentro = PlantillaRequisitos.ParaCentro(contrato.CentroId);
        var requisito = delCentro.AnadirRequisito(pedido, null, DelNivel);
        var delCliente = PlantillaRequisitos.ParaExigenciasDe(contrato.ClienteEmpresarialId);
        delCliente.AnadirRequisito(pedido, null, DelNivel with { Origen = OrigenRequisito.ExigenciaN3 });
        tce.PlantillasRequisitos.AddRange(delCentro, delCliente);
        await tce.SaveChangesAsync();
        foreach (var tipo in await tce.TiposDocumento.Where(t => t.Id != pedido.Id).ToListAsync())
            tce.EquivalenciasDocumentales.Add(EquivalenciaDocumental.Crear(tipo, requisito));
        await tce.SaveChangesAsync();
        return (requisito.Id, pedido.Id);
    }

    private async Task<(Guid Documento, Guid Requisito)> NivelDeEmpresaAsync(Guid tenant, string cif, bool declarar)
    {
        const string nombrePedido = "Seguro de responsabilidad civil";
        const string nombreEquivalente = "Certificado de la aseguradora";
        await using var tce = Contexto(tenant);
        if (!await tce.TiposDocumento.AnyAsync(t => t.Nombre == nombrePedido))
        {
            tce.TiposDocumento.AddRange(new[] { nombrePedido, nombreEquivalente }.Select((nombre, orden) => new TipoDocumento(
                nombre, null, false, 20 + orden, AmbitoAplicacion.Empresa, sensibilidad: SensibilidadDocumental.SinDatosPersonales)));
            await tce.SaveChangesAsync();
        }
        var pedido = await tce.TiposDocumento.SingleAsync(t => t.Nombre == nombrePedido);
        var equivalente = await tce.TiposDocumento.SingleAsync(t => t.Nombre == nombreEquivalente);
        var cliente = Empresa.CrearComoCliente($"Cliente empresarial {cif}", cif, false, null, null);
        tce.Empresas.Add(cliente);
        var centro = new Centro(cliente.Id, cliente.Id, $"Centro de {cif}");
        tce.Centros.Add(centro);
        await tce.SaveChangesAsync();
        var contratista = await tce.Empresas.SingleAsync(e => e.Cif == "B10380194");
        var plantilla = PlantillaRequisitos.ParaExigenciasDe(cliente.Id);
        var requisito = plantilla.AnadirRequisito(pedido, null, DelNivel with { Origen = OrigenRequisito.ExigenciaN3 });
        tce.PlantillasRequisitos.Add(plantilla);
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, _hoy.AddDays(-10), null, null);
        contrato.VincularTenantContratista(_tec.Id);
        tce.ContratosAcceso.Add(contrato);
        await tce.SaveChangesAsync();
        if (declarar)
            tce.EquivalenciasDocumentales.Add(EquivalenciaDocumental.Crear(equivalente, requisito));
        var evidencia = Evidencia(contrato.Id, _tec.Id, equivalente.Id, trabajador: null);
        tce.EvidenciasInbound.Add(evidencia);
        await tce.SaveChangesAsync();
        return (evidencia.DocumentoOrigenId, requisito.Id);
    }

    private async Task<Guid> TrabajadorAsignadoAsync(CaeManager.Infrastructure.Persistence.CaeManagerDbContext tce) =>
        (await tce.EvidenciasInbound.SingleAsync(e => e.DocumentoOrigenId == _docAceptado)).TrabajadorOrigenId!.Value;

    private Task<Dictionary<Guid, Cobertura>> CoberturasAsync(Guid tenant, Guid usuario) =>
        ComoRuntimeAsync(tenant, usuario, $"SELECT * FROM {ConEquivalencias};", async lector =>
        {
            var filas = new Dictionary<Guid, Cobertura>();
            while (await lector.ReadAsync())
                filas.Add(lector.GetGuid(1), new Cobertura(lector.GetString(3), lector.IsDBNull(4) ? null : lector.GetString(4),
                    lector.IsDBNull(5) ? null : lector.GetString(5), lector.IsDBNull(7) ? null : lector.GetFieldValue<DateOnly>(7),
                    lector.IsDBNull(8) ? null : lector.GetFieldValue<DateOnly>(8), lector.IsDBNull(10) ? null : lector.GetString(10),
                    lector.GetFieldValue<Guid[]>(16), lector.GetBoolean(17)));
            return filas;
        });

    private Task<long> DiferenciasConLaV3Async()
    {
        var nueva = $"SELECT {ColumnasComunes} FROM {ConEquivalencias}";
        var anterior = $"SELECT {ColumnasComunes} FROM {ConEnlaces}";
        return ComoRuntimeAsync(_tec.Id, _usuarioTec,
            $"SELECT count(*) FROM (({nueva} EXCEPT ALL {anterior}) UNION ALL ({anterior} EXCEPT ALL {nueva})) d;",
            async lector =>
            {
                await lector.ReadAsync();
                return lector.GetInt64(0);
            });
    }

    private async Task<T> ComoRuntimeAsync<T>(Guid tenant, Guid usuario, string sql, Func<NpgsqlDataReader, Task<T>> leer)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: usuario,
            local: true, transaccion: transaccion);
        await using var comando = new NpgsqlCommand(sql, conexion, transaccion);
        await using var lector = await comando.ExecuteReaderAsync();
        return await leer(lector);
    }
}
