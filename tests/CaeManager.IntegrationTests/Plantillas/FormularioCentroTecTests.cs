using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.FormulariosCentro;
using CaeManager.Domain.Plantillas;
using CaeManager.Infrastructure.Inbound.FormulariosCentro;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.IntegrationTests.DocumentosIa;
using CaeManager.Web.Reportes;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;
using Fuente = CaeManager.Application.Inbound.FormulariosCentro.FuenteFormularioCentro;

namespace CaeManager.IntegrationTests.Plantillas;

public class FormularioCentroTecTests
{
    private readonly PreparadorFormularioCentroTec _motor = new(new CompositorFormularioCentroEnProcesoAparte(LectorPdfDePruebas.Crear()));
    private readonly DatosFormularioTec _datos;
    private readonly Guid[] _seleccion;
    private readonly byte[] _pdf;
    private readonly FormularioCentroTec _plantilla;
    private readonly CampoFormularioCentro _nombre = Campo(Fuente.TrabajadorNombre, 2, 20, 100);
    private readonly CampoFormularioCentro _puesto = Campo(Fuente.TrabajadorPuesto, 2, 240, 100) with { Obligatorio = true, Abierto = true };

    private static CampoFormularioCentro Campo(Fuente fuente, int pagina, double x, double y) =>
        new(Guid.NewGuid(), fuente, TipoElementoPlantilla.Texto, pagina, x, y, 170, 15);

    public FormularioCentroTecTests()
    {
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();
        var tec = Guid.NewGuid();
        var contrato = Guid.NewGuid();
        var empresa = Guid.NewGuid();
        var personas = new[] { "Ana", "Bruno", "Celia", "Diego", "Elena" }.Select(nombre =>
            new AsignadoFormularioTec(tec, contrato, empresa, Guid.NewGuid(), nombre, null, null)).ToList();
        _seleccion = personas.Select(p => p.TrabajadorId).ToArray();
        _datos = new(tec, contrato, empresa, "Montajes", "B10380194", "Delta Sur", "Teruel", null,
            "T-24", new DateOnly(2020, 1, 1), null, null, null, null, null, personas);
        using var documento = new PdfDocument();
        foreach (var titulo in new[] { "Portada", "Listado", "Cierre" })
        {
            using var g = XGraphics.FromPdfPage(documento.AddPage());
            g.DrawString(titulo, new XFont(EmbeddedFontResolver.NombreFuente, 10), XBrushes.Black, new XPoint(20, 30));
        }
        using var salida = new MemoryStream();
        documento.Save(salida);
        _pdf = salida.ToArray();
        _plantilla = new(tec, contrato, empresa, Guid.NewGuid(), "es", EstadoConfiguracionPlantilla.Confirmada,
            FormatoOrigenPlantilla.PdfVisual, Convert.ToHexString(SHA256.HashData(_pdf)),
            [Campo(Fuente.EmpresaRazonSocial, 1, 20, 50), Campo(Fuente.CentroNombre, 2, 20, 50), Campo(Fuente.ContratoReferencia, 3, 20, 50)],
            new(2, 2, 25, [_nombre, _puesto]));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task La_cuenta_del_Operador_CAE_Outbound_debe_seguir_activa_al_confirmar(bool subir, bool retirar)
    {
        var tec = Guid.NewGuid();
        var origen = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var usuario = new CurrentUserServiceFalso(actor, "Administrador", origen, porOperacion: true, papel: PapelActivo.Outbound);
        var puerta = new AutorizacionInbound(usuario);
        var tenant = new TenantActualAmbiental { TenantId = tec };
        var memoria = new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        var prueba = new Escritura(tec, actor, origen, retirar);
        Result resultado;
        if (subir)
        {
            var handler = new SubirFormularioCentroTecCommandHandler(puerta, tenant, usuario, prueba, prueba, prueba,
                memoria, prueba, NullLogger<SubirFormularioCentroTecCommandHandler>.Instance, prueba);
            using var pdf = new MemoryStream(_pdf, writable: false);
            resultado = await handler.Handle(new(prueba.Copia.Id, null, pdf, pdf.Length), default);
        }
        else
        {
            memoria.TryReservar(_pdf.Length, out var reserva).Should().BeTrue();
            var copia = prueba.Copia;
            var edicion = new EdicionFormularioCentroTec(copia.TenantTceId, copia.ContratoAccesoId, copia.RequisitoId,
                copia.TipoDocumentoTceId, "Empresa", copia.PublicacionId, "es", copia.VersionOrigenId, 1, copia.HuellaSha256,
                "PdfVisual", null, null, new DateOnly(2020, 1, 1), null, null, "[]");
            prueba.Descarga = new(edicion, [new(_pdf.ToArray(), [], [], [])], reserva, copia.DestinatarioCentroId,
                copia.EmpresaId, new Dictionary<Guid, Guid>());
            var handler = new GenerarFormularioCentroTecCommandHandler(puerta, tenant, usuario, prueba, prueba, prueba,
                prueba, NullLogger<GenerarFormularioCentroTecCommandHandler>.Instance, prueba);
            var generado = await handler.Handle(new(new(copia.ContratoAccesoId, copia.PublicacionId, "es", [], [])), default);
            if (generado.EsExitoso)
                generado.Valor.Dispose();
            resultado = generado;
        }

        prueba.Intentos.Should().Be(1);
        resultado.EsExitoso.Should().Be(!retirar);
        prueba.Confirmada.Should().Be(!retirar);
        prueba.Compensada.Should().Be(retirar);
        if (retirar)
            resultado.Error.Should().Be(FormularioCentroErrores.NoDisponible);
    }

    private sealed class Escritura : IAdministradorDelTenantPropietario, ISender, IFileStorageService,
        IGeneracionesFormularioCentroTec, IDevolucionesFormularioCentroTec, ITransaccionDeComando, IMedidorPaginasPdf
    {
        private readonly Guid _actor;
        private readonly Guid _origen;
        private readonly bool _retirar;

        public Escritura(Guid tec, Guid actor, Guid origen, bool retirar)
        {
            (_actor, _origen, _retirar) = (actor, origen, retirar);
            Copia = new(tec, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, "es", $"{tec:N}/original.pdf", new string('a', 64),
                actor, DateTime.UtcNow.AddMinutes(-1), false, []);
            // La lectura del registro devuelve una copia ya sellada por el interceptor.
            typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(Copia, tec);
        }

        public GeneracionFormularioCentroTec Copia { get; }
        public DescargaFormularioCentroTec? Descarga { get; set; }
        public bool AdmiteOperacionIndependiente => true;
        public int Intentos { get; private set; }
        public bool Confirmada { get; private set; }
        public bool Compensada { get; private set; }

        public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default)
            => Task.FromResult(usuarioId == _actor && tenantId == _origen && (!_retirar || Intentos == 0));

        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            var resultado = await operacion(cancellationToken);
            Confirmada = resultado.EsExitoso;
            return resultado;
        }

        public Task<bool> GuardarAsync(IReadOnlyList<GeneracionFormularioCentroTec> generaciones, CancellationToken ct)
            => Task.FromResult(++Intentos == 1);
        public Task<bool> GuardarAsync(DevolucionFormularioCentroTec devolucion, CancellationToken ct)
            => Task.FromResult(++Intentos == 1);
        public Task<EstadoDevolucionCentroTec?> ObtenerAsync(Guid generacionId, CancellationToken ct)
            => Task.FromResult<EstadoDevolucionCentroTec?>(new(Copia, null, false));
        public Task<PaginaCopiasFormularioTec> ListarAsync(Guid tenantTecId, ObtenerCopiasFormularioCentroTecQuery consulta, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<TamanoPaginaPdf>>> MedirAsync(byte[] contenidoPdf, CancellationToken cancellationToken = default)
            => Task.FromResult(Result.Exito<IReadOnlyList<TamanoPaginaPdf>>([new(595, 842)]));
        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
            => Task.FromResult($"{Copia.TenantId:N}/nueva.pdf");
        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            identificador.Should().Be($"{Copia.TenantId:N}/nueva.pdf");
            Compensada = true;
            return Task.CompletedTask;
        }

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<T> Send<T>(IRequest<T> request, CancellationToken cancellationToken = default)
            => request is DescargarFormularioCentroTecQuery ? Task.FromResult((T)(object)Descarga!) : throw new NotSupportedException();
        public Task Send<T>(T request, CancellationToken cancellationToken = default) where T : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<T> CreateStream<T>(IStreamRequest<T> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private IAsyncEnumerable<CopiaFormularioTec> Generar(FormularioCentroTec? plantilla = null, DatosFormularioTec? datos = null,
        byte[]? pdf = null, Dictionary<CasillaFormularioTec, string>? cambios = null) =>
        _motor.GenerarAsync(plantilla ?? _plantilla, pdf ?? _pdf, datos ?? _datos, _seleccion, cambios ?? [], default);

    [Fact]
    public async Task La_tabla_repite_solo_su_pagina_respeta_filas_y_desplaza_el_cierre()
    {
        var copia = await Generar(cambios: new() { [new(_puesto.Id, _seleccion[2])] = "Electricista" }).SingleAsync();
        copia.ObligatoriosVacios.Should().HaveCount(4).And.NotContain(new CasillaFormularioTec(_puesto.Id, _seleccion[2]));
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(copia.Relleno.Pdf);
        pdf.NumberOfPages.Should().Be(5);
        pdf.GetPage(1).Text.Should().Contain("Montajes");
        pdf.GetPage(2).Text.Should().Contain("Ana").And.Contain("Bruno").And.NotContain("Celia");
        pdf.GetPage(3).Text.Should().Contain("Celia").And.Contain("Electricista").And.Contain("Diego").And.NotContain("Ana");
        pdf.GetPage(4).Text.Should().Contain("Elena").And.NotContain("Bruno").And.NotContain("Electricista");
        foreach (var pagina in new[] { 2, 3, 4 })
            pdf.GetPage(pagina).Text.Should().Contain("Teruel").And.Contain("Listado");
        pdf.GetPage(5).Text.Should().Contain("T-24").And.Contain("Cierre");
    }

    /// <summary>Más copias de las que se mandan de una vez: llegan todas, en su orden y cada una con su Trabajador.</summary>
    [Fact]
    public async Task Un_lote_que_no_cabe_en_una_peticion_se_compone_entero_y_en_orden()
    {
        var personas = Enumerable.Range(0, PreparadorFormularioCentroTec.CopiasPorPeticion + 5)
            .Select(i => _datos.Asignados[0] with { TrabajadorId = Guid.NewGuid(), Nombre = $"Persona{i:000}" }).ToList();
        var individual = _plantilla with { Tabla = null, Campos = [_nombre] };

        var copias = await _motor.GenerarAsync(individual, _pdf, _datos with { Asignados = personas },
            personas.Select(p => p.TrabajadorId).ToArray(), new Dictionary<CasillaFormularioTec, string>(), default).ToListAsync();

        copias.Select(c => c.Trabajadores.Single()).Should().Equal(personas.Select(p => p.TrabajadorId));
        for (var i = 0; i < copias.Count; i++)
        {
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(copias[i].Relleno.Pdf);
            pdf.GetPage(2).Text.Should().Contain($"Persona{i:000}");
        }
    }

    [Fact]
    public async Task Las_copias_individuales_aislan_los_datos_y_conservan_el_original_verificado()
    {
        var individual = _plantilla with { Tabla = null, Campos = [_nombre, _puesto] };
        var i = 0;
        await foreach (var copia in Generar(individual))
        {
            Array.Clear(_pdf);
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(copia.Relleno.Pdf);
            var texto = pdf.GetPage(2).Text;
            copia.Trabajadores.Should().Equal(_seleccion[i]);
            texto.Should().Contain(_datos.Asignados[i].Nombre);
            foreach (var otra in _datos.Asignados.Where(a => a.TrabajadorId != _seleccion[i]))
                texto.Should().NotContain(otra.Nombre);
            i++;
        }
        i.Should().Be(5);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AcroForm_respeta_el_bloqueo_del_campo_y_rechaza_reutilizar_una_copia_con_datos(bool abierto)
    {
        var original = RellenadorPlantillaPdfServiceTests.CrearPdfConCampoAcroForm("Nombre");
        var acro = _plantilla with
        {
            Tabla = null,
            Formato = FormatoOrigenPlantilla.PdfConCampos,
            HuellaSha256 = Convert.ToHexString(SHA256.HashData(original)),
            Campos = [_nombre with { Pagina = 1, NombreAcroForm = "Nombre", Abierto = abierto }],
        };
        var copia = (await Generar(acro, pdf: original).FirstAsync()).Relleno.Pdf;
        using var lectura = PdfReader.Open(new MemoryStream(copia), PdfDocumentOpenMode.Modify);
        var campo = lectura.AcroForm.Fields["Nombre"]!;
        campo.Elements.GetString("/V").Should().Be("Ana");
        (campo.Elements.GetInteger("/Ff") & 1).Should().Be(abierto ? 0 : 1);
        var usada = acro with { HuellaSha256 = Convert.ToHexString(SHA256.HashData(copia)) };
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(usada, pdf: copia).FirstAsync());
    }

    [Fact]
    public async Task Antes_de_la_primera_copia_se_rechazan_ambitos_mezclados_y_cambios_no_autorizados()
    {
        var filas = _datos.Asignados.ToArray();
        var ultima = filas[^1];
        foreach (var otra in new[] { ultima with { EmpresaId = Guid.NewGuid() }, ultima with { ContratoId = Guid.NewGuid() },
                     ultima with { TenantTecId = Guid.NewGuid() }, ultima with { TrabajadorId = _seleccion[0] } })
        {
            filas[^1] = otra;
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(datos: _datos with { Asignados = filas }).FirstAsync());
        }
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(_plantilla with { Estado = EstadoConfiguracionPlantilla.Borrador }).FirstAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(_plantilla with { ContratoId = Guid.NewGuid() }).FirstAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(cambios: new() { [new(_nombre.Id, _seleccion[0])] = "Otro" }).FirstAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(cambios: new() { [new(_puesto.Id, Guid.NewGuid())] = "Otro" }).FirstAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(pdf: [1, 2, 3]).FirstAsync());
    }

    [Fact]
    public async Task La_tabla_no_mezcla_datos_de_empresa_con_filas_ni_deja_que_el_texto_invada_otro_campo()
    {
        var solapado = Campo(Fuente.EmpresaCif, 2, 20, 125);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(_plantilla with { Campos = [solapado] }).SingleAsync());
        var corta = _plantilla.Tabla! with { Paso = 2, Columnas = [_nombre with { Alto = 2 }] };
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(_plantilla with { Tabla = corta }).SingleAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(cambios: new() { [new(_puesto.Id, _seleccion[0])] = new string('W', 120) }).SingleAsync());
    }

    [Fact]
    public async Task Una_columna_no_puede_invadir_la_fila_siguiente_ni_salir_del_PDF()
    {
        foreach (var campo in new[] { _puesto with { Y = 125 }, _puesto with { X = 10000 }, _puesto with { Y = double.NaN } })
        {
            var tabla = _plantilla.Tabla! with { Columnas = [_nombre, campo] };
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await Generar(_plantilla with { Tabla = tabla }).FirstAsync());
        }
    }
}
