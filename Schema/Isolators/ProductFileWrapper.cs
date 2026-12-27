// Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.

namespace Schema.Isolators;

public class ProductFileWrapper
{
    public static IFile GetFromFactory()
    {
        return FactoryContainer.Resolve<ZipFileWrapper>() ?? (IFile)new PackageFile(DirectoryWrapper.GetFromFactory(), FileWrapper.GetFromFactory());
    }
}
