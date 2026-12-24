using Microsoft.AspNetCore.Http.Features;
using NETWebServer.Bench.Common;
using NETWebServer.Bench.Kestrel;

return await SubjectProgram.RunAsync(args, settings => settings.Form == SubjectForm.Bare
    ? new KestrelSubject<IFeatureCollection>(settings, new BareApplication())
    : new KestrelSubject<KestrelExchange>(settings, new IntegratedApplication(settings)));
