using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.IO;
// Generate .NET declarations from the built-in Windows UI Automation type library.
class ImportAccessibility : ITypeLibImporterNotifySink
{
    [DllImport("oleaut32.dll",CharSet=CharSet.Unicode,PreserveSig=false)]
    static extern void LoadTypeLibEx(string path, int registration,
        out System.Runtime.InteropServices.ComTypes.ITypeLib library);
    public void ReportEvent(ImporterEventKind kind,int code,string message){
        if(kind==ImporterEventKind.ERROR_REFTOINVALIDTYPELIB)Console.Error.WriteLine(message);
    }
    public Assembly ResolveRef(object lib){return null;}
    static void Main(){
        System.Runtime.InteropServices.ComTypes.ITypeLib library;
        LoadTypeLibEx(Path.Combine(Environment.SystemDirectory,"UIAutomationCore.dll"),2,out library);
        var generated=new TypeLibConverter().ConvertTypeLibToAssembly(library,"WindowsAccessibility.dll",
            TypeLibImporterFlags.ImportAsX64,new ImportAccessibility(),null,null,"WindowsAccessibility",null);
        generated.Save("WindowsAccessibility.dll");
    }
}
