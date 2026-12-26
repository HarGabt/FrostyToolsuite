using FrostySdk.Attributes;
using FrostySdk.Ebx;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace FrostySdk.IO
{
    internal sealed class EbxUnknownFieldValue
    {
        public EbxField Field { get; }
        public object Value { get; }

        public EbxUnknownFieldValue(EbxField field, object value)
        {
            Field = field;
            Value = value;
        }
    }

    internal static class EbxUnknownFieldStore
    {
        private static readonly ConditionalWeakTable<object, List<EbxUnknownFieldValue>> s_fields
            = new ConditionalWeakTable<object, List<EbxUnknownFieldValue>>();

        public static void Add(object obj, EbxField field, object value)
        {
            bool canPreserve = field.DebugCategory == EbxFieldCategory.ArrayType
                ? CanPreserveListItem(field.DebugType)
                : CanPreserve(field.DebugType);
            if (!canPreserve)
            {
                return;
            }

            List<EbxUnknownFieldValue> fields = s_fields.GetOrCreateValue(obj);
            int index = fields.FindIndex(existing => existing.Field.DataOffset == field.DataOffset);
            EbxUnknownFieldValue unknownField = new EbxUnknownFieldValue(field, value);
            if (index == -1)
            {
                fields.Add(unknownField);
            }
            else
            {
                fields[index] = unknownField;
            }
        }

        public static bool TryGetFields(object obj, out List<EbxUnknownFieldValue> fields)
        {
            return s_fields.TryGetValue(obj, out fields);
        }

        private static bool CanPreserve(EbxFieldType type)
        {
            switch (type)
            {
                case EbxFieldType.TypeRef:
                case EbxFieldType.Delegate:
                case EbxFieldType.FileRef:
                case EbxFieldType.CString:
                case EbxFieldType.Pointer:
                case EbxFieldType.Enum:
                case EbxFieldType.Float32:
                case EbxFieldType.Float64:
                case EbxFieldType.Boolean:
                case EbxFieldType.Int8:
                case EbxFieldType.UInt8:
                case EbxFieldType.Int16:
                case EbxFieldType.UInt16:
                case EbxFieldType.Int32:
                case EbxFieldType.UInt32:
                case EbxFieldType.Int64:
                case EbxFieldType.UInt64:
                case EbxFieldType.Guid:
                case EbxFieldType.Sha1:
                case EbxFieldType.String:
                case EbxFieldType.ResourceRef:
                case EbxFieldType.BoxedValueRef:
                    return true;

                default:
                    return false;
            }
        }

        // lists are only kept for plain values: links, structs, enums and boxed values need more than the value written back
        public static bool CanPreserveListItem(EbxFieldType type)
        {
            switch (type)
            {
                case EbxFieldType.Pointer:
                case EbxFieldType.Enum:
                case EbxFieldType.BoxedValueRef:
                    return false;

                default:
                    return CanPreserve(type);
            }
        }
    }

    public class EbxReaderRiff : EbxReaderV2
    {
        private List<uint> dataOffsets = new List<uint>();
        private List<uint> pointerOffsets = new List<uint>();
        private List<uint> resourceRefOffsets = new List<uint>();
        private List<uint> importOffsets = new List<uint>();
        private List<uint> typeInfoOffsets = new List<uint>();

        private long dataStartOffset;


        public EbxReaderRiff(Stream InStream, FileSystemManager fs, bool inPatched)
            : base(InStream, true)
        {
            if (std == null && fs != null && fs.HasFileInMemoryFs("SharedTypeDescriptors.ebx"))
            {
                std = new EbxSharedTypeDescriptors(fs, "SharedTypeDescriptors.ebx");
                if (fs.HasFileInMemoryFs("SharedTypeDescriptors_patch.ebx"))
                {
                    patchStd = new EbxSharedTypeDescriptors(fs, "SharedTypeDescriptors_patch.ebx");
                }
            }

            Position = 0;
            patched = inPatched;

            // RIFF
            magic = (EbxVersion)ReadUInt();
            if (magic != EbxVersion.Version6)
            {
                throw new InvalidDataException("Ebx not in RIFF format."); // RIFX and LIST
            }
            uint size = ReadUInt();

            // EBX
            uint ebxHeader = ReadUInt(Endian.Big);
            if (ebxHeader != (uint)RiffEbxSection.EBX && ebxHeader != (uint)RiffEbxSection.EBXS) // EBXS ????
            {
                throw new InvalidDataException("Not valid EBX/EBXS.");
            }

            // EBXD
            if (ReadUInt(Endian.Big) != (uint)RiffEbxSection.EBXD)
            {
                throw new InvalidDataException("Not valid EBXD chunk.");
            }

            uint ebxdSize = ReadUInt();

            long ebxdOffset = Position;

            Pad(16);

            dataStartOffset = Position;

            Position = ebxdOffset + ebxdSize;

            Pad(2);

            // EFIX
            if (ReadUInt(Endian.Big) != (uint)RiffEbxSection.EFIX)
            {
                throw new InvalidDataException("Not valid EFIX chunk.");
            }
            uint efixSize = ReadUInt();

            long efixOffset = Position;

            fileGuid = ReadGuid();
            uint classGuidCount = ReadUInt();

            for (int i = 0; i < classGuidCount; i++)
            {
                classGuids.Add(ReadGuid());
            }

            uint signatureCount = ReadUInt();

            for (int i = 0; i < signatureCount; i++)
            {
                byte[] signature = ReadBytes(4);
                {
                    Guid classGuid = classGuids[i];
                    byte[] classGuidBytes = classGuid.ToByteArray();

                byte[] typeInfoGuidByteArray = new byte[16];
                Array.Copy(classGuidBytes, 4, typeInfoGuidByteArray, 0, 12);
                Array.Copy(signature, 0, typeInfoGuidByteArray, 12, 4);

                Guid typeInfoGuid = new Guid(typeInfoGuidByteArray);
                classGuids[i] = typeInfoGuid;
                }
            }

            exportedCount = ReadUInt();
            uint dataOffsetCount = ReadUInt();

            for (int i = 0; i < dataOffsetCount; i++)
            {
                uint offset = ReadUInt();
                dataOffsets.Add(offset);

                long curPos = Position;
                Position = dataStartOffset + offset;

                instances.Add
                (
                    new EbxInstance
                    {
                        ClassRef = ReadUShort(),
                        Count = 1,
                        IsExported = (i < exportedCount)
                    }
                );

                Position = curPos;
            }

            uint pointerOffsetCount = ReadUInt();
            for (int i = 0; i < pointerOffsetCount; i++)
            {
                pointerOffsets.Add(ReadUInt());
            }

            uint resourceRefOffsetCount = ReadUInt();
            for (int i = 0; i < resourceRefOffsetCount; i++)
            {
                resourceRefOffsets.Add(ReadUInt());
            }

            uint importReferenceCount = ReadUInt();
            for (int i = 0; i < importReferenceCount; i++)
            {
                EbxImportReference import = new EbxImportReference
                {
                    FileGuid = ReadGuid(),
                    ClassGuid = ReadGuid()
                };

                imports.Add(import);

                if (!dependencies.Contains(import.FileGuid))
                    dependencies.Add(import.FileGuid);
            }

            uint importOffsetCount = ReadUInt();
            for (int i = 0; i < importOffsetCount; i++)
            {
                importOffsets.Add(ReadUInt());
            }

            uint typeInfoOffsetCount = ReadUInt();
            for (int i = 0; i < typeInfoOffsetCount; i++)
            {
                typeInfoOffsets.Add(ReadUInt());
            }

            arraysOffset = ReadUInt();
            boxedValuesOffset = ReadUInt();
            stringsOffset = ReadUInt() + dataStartOffset;

            if (Position != efixOffset + efixSize)
            {
                Position = efixOffset + efixSize;
            }

            // EBXX
            if (ReadUInt(Endian.Big) != (uint)RiffEbxSection.EBXX)
            {
                throw new InvalidDataException("Not valid EBXX chunk.");
            }
            uint ebxxSize = ReadUInt();
            long ebxxOffset = Position;
            arrayCount = ReadUInt();
            boxedValuesCount = ReadUInt();

            for (int i = 0; i < arrayCount; i++)
            {
                uint offset = ReadUInt();
                uint count = ReadUInt();
                uint hash = ReadUInt();
                ushort type = ReadUShort();
                ushort classRef = ReadUShort();

                arrays.Add
                (
                    new EbxArray
                    {
                        Offset = offset,
                        Count = count,
                        Hash = hash,
                        ClassRef = classRef
                    }
                );
            }

            for (var i = 0; i < boxedValuesCount; i++)
            {
                uint offset = ReadUInt();
                uint count = ReadUInt();
                uint hash = ReadUInt();
                ushort type = ReadUShort();
                ushort classRef = ReadUShort();

                boxedValues.Add
                (
                    new EbxBoxedValue
                    {
                        Offset = offset,
                        Hash = hash,
                        Type = type,
                        ClassRef = classRef
                    }
                );
            }

            // return early if game has SharedTypeDescriptors
            // games without it will have reflection data stored directly in the EBX instead
            if (std != null)
            {
                Position = dataStartOffset;
                return;
            }

            if (Position != ebxxOffset + ebxxSize)
            {
                Position = ebxxOffset + ebxxSize;
            }

            // REFL
            if (ReadUInt(Endian.Big) != 0x5245464C)
            {
                throw new InvalidDataException("Not valid REFL chunk.");
            }
            uint reflSize = ReadUInt();

            uint numTypes = ReadUInt();
            classGuids.Clear();
            for (int i = 0; i < numTypes; i++)
            {
                classGuids.Add(ReadGuid());
                ReadUInt();
            }

            // skip ahead to string table
            uint numDescriptors = ReadUInt();
            long descriptorsPos = Position;
            Position += numDescriptors * 16;
            uint numFields = ReadUInt();
            long fieldsPos = Position;
            Position += numFields * 12;

            // don't know if these are important yet, doesn't seem like it though
            uint unkStructCount0 = ReadUInt();
            Position += unkStructCount0 * 12;
            uint unkStructCount1 = ReadUInt();
            Position += unkStructCount1 * 8;
            long stringTablePos = Position;

            Position = descriptorsPos;
            for (int i = 0; i < numDescriptors; i++)
            {
                EbxClass classType = new EbxClass();

                uint nameOffset = ReadUInt();
                classType.FieldIndex = (int)ReadUInt();
                classType.FieldCount = ReadUShort();
                classType.Type = (ushort)(ReadUShort() >> 1);
                classType.Size = ReadUShort();
                classType.Alignment = (byte)ReadUShort();
                classType.SecondSize = 0;

                long curPos = Position;
                Position = stringTablePos + nameOffset;
                classType.Name = ReadNullTerminatedString();
                Position = curPos;
                ClassTypes.Add(classType);
            }

            Position = fieldsPos;
            for (int i = 0; i < numFields; i++)
            {
                EbxField fieldType = new EbxField();

                uint nameOffset = ReadUInt();
                fieldType.DataOffset = ReadUInt();
                fieldType.Type = (ushort)(ReadUShort() >> 1);
                fieldType.ClassRef = ReadUShort();
                fieldType.SecondOffset = 0;

                long curPos = Position;
                Position = stringTablePos + nameOffset;
                fieldType.Name = ReadNullTerminatedString();
                Position = curPos;
                fieldTypes.Add(fieldType);
            }

            Position = dataStartOffset;
        }

        internal override void InternalReadObjects()
        {
            //EbxClass c = std.GetClass(classGuids[0]).Value;
            foreach (EbxInstance inst in instances)
            {
                Type objType = TypeLibrary.GetType(classGuids[inst.ClassRef]);
                for (int i = 0; i < inst.Count; i++)
                {
                    objects.Add(TypeLibrary.CreateObject(objType));
                    refCounts.Add(0);
                }
            }

            int typeId = 0;
            int index = 0;

            for (int i = 0; i < instances.Count; i++)
            {
                EbxInstance inst = instances[i];

                for (int j = 0; j < inst.Count; j++)
                {
                    dynamic obj = objects[typeId++];

                    EbxClass classType;
                    if (std != null)
                    {
                        Type objType = obj.GetType();
                        classType = GetClass(objType);
                    }
                    else
                    {
                        // need to use this when the EBX contains reflection data
                        classType = ClassTypes[inst.ClassRef];
                    }

                    Pad(classType.Alignment);

                    Guid instanceGuid = Guid.Empty;
                    if (inst.IsExported)
                    {
                        instanceGuid = ReadGuid();
                    }

                    long classPos = Position;

                    obj.SetInstanceGuid(new AssetClassGuid(instanceGuid, index++));

                    debugInformation.PushDebugOffset(obj.__InstanceGuid.ToString(), Position, true);

                    try
                    {
                        ReadClass(classType, obj, Position);
                    }
                    catch (Exception e)
                    {
                        readErrors.Add(string.Format("object {0} ({1}): {2}", index - 1, classType.Name, e.Message));
                    }

                    Position = classPos + classType.Size;
                }
            }
        }

        internal override EbxClass GetClass(EbxClass? classType, int index)
        {
            EbxClass? newClassType = null;

            // for games without SharedTypeDescriptors
            if (std == null)
            {
                newClassType = ClassTypes[index];
                if (newClassType.HasValue)
                {
                    TypeLibrary.AddType(newClassType.Value.Name);
                }
                return newClassType.Value;
            }

            Guid? guid = null;

            if (!classType.HasValue && index < classGuids.Count)
            {
                guid = classGuids[index];
                newClassType = patchStd?.GetClass(guid.Value);
                if (!newClassType.HasValue)
                {
                    newClassType = std.GetClass(guid.Value);
                }
            }
            else
            {
                guid = std.GetGuid(index);

                if (classType.Value.SecondSize == 1)
                {
                    guid = patchStd.GetGuid(index);
                    newClassType = patchStd.GetClass(index);

                    if (newClassType == null)
                    {
                        newClassType = std.GetClass(guid.Value);
                    }
                }
                else
                {
                    newClassType = std.GetClass(index);
                }
            }

            if (newClassType.HasValue)
            {
                TypeLibrary.AddType(newClassType.Value.Name, guid);
            }

            return newClassType.Value;
        }

        internal override object ReadClass(EbxClass classType, object obj, long startOffset)
        {
            if (obj == null)
            {
                Position += classType.Size;
                Pad(classType.Alignment);
                return null;
            }
            Type objType = obj.GetType();

            for (int j = 0; j < classType.FieldCount; j++)
            {
                EbxField fieldType;
                PropertyInfo fieldProp;
                if (std != null)
                {
                    fieldType = GetField(classType, classType.FieldIndex + j);
                    fieldProp = GetProperty(objType, fieldType);
                }
                else
                {
                    // for games without SharedTypeDescriptors
                    fieldType = fieldTypes[classType.FieldIndex + j];
                    fieldProp = objType.GetProperty(fieldType.Name);
                }

                IsReferenceAttribute attr = (fieldProp != null)
                    ? fieldProp.GetCustomAttribute<IsReferenceAttribute>()
                    : null;

                if (fieldType.DebugType == EbxFieldType.Inherited)
                {
                    ReadClass(GetClass(classType, fieldType.ClassRef), obj, startOffset);
                }
                else
                {
                    if (fieldType.DebugType == EbxFieldType.ResourceRef
                        || fieldType.DebugType == EbxFieldType.TypeRef
                        || fieldType.DebugType == EbxFieldType.FileRef
                        || fieldType.DebugType == EbxFieldType.BoxedValueRef
                        || fieldType.DebugType == EbxFieldType.UInt64
                        || fieldType.DebugType == EbxFieldType.Int64
                        || fieldType.DebugType == EbxFieldType.Float64)
                    {
                        // Structure alignment
                        Pad(8);
                    }
                    else if (fieldType.DebugType == EbxFieldType.Array
                        || fieldType.DebugType == EbxFieldType.Pointer)
                    {
                        Pad(4);
                    }

                    // @temp
                    //if (fieldType.DebugType != EbxFieldType.Struct)
                    //{
                    //    if ((Position - startOffset) != fieldType.DataOffset)
                    //        Console.WriteLine("Offset misalignment: " + fieldType.DebugType);
                    //}

                    Position = fieldType.DataOffset + startOffset;

                    if (fieldType.DebugCategory == EbxFieldCategory.ArrayType)
                    {
                        if (fieldProp != null) { debugInformation.PushDebugOffset($"_{fieldProp.Name}", Position); }
                        long arrayPos = Position;
                        int arrayOffset = ReadInt();
                        Position += arrayOffset - 8;

                        int count = ReadInt();
                        List<object> unknownList = fieldProp == null && EbxUnknownFieldStore.CanPreserveListItem(fieldType.DebugType)
                            ? new List<object>()
                            : null;

                        for (int i = 0; i < count; i++)
                        {
                            if (fieldProp != null) { debugInformation.PushDebugOffset($"_{i}", Position); }
                            object value = ReadField(classType, fieldType.DebugType, fieldType.ClassRef, (attr != null));
                            if (fieldProp != null) { debugInformation.PopDebugOffset(); }
                            if (fieldProp != null)
                            {
                                try { fieldProp.GetValue(obj).GetType().GetMethod("Add").Invoke(fieldProp.GetValue(obj), new object[] { value }); }
                                catch (Exception) { }
                            }
                            unknownList?.Add(value);
                            if (fieldType.DebugType == EbxFieldType.Pointer || fieldType.DebugType == EbxFieldType.CString)
                            {
                                Pad(8);
                            }
                        }
                        Position = arrayPos;
                        if (unknownList != null)
                        {
                            EbxUnknownFieldStore.Add(obj, fieldType, unknownList);
                        }
                        if (fieldProp != null) { debugInformation.PopDebugOffset(); }
                    }
                    else
                    {
                        if (fieldProp != null) { debugInformation.PushDebugOffset($"_{fieldProp.Name}", Position); }
                        object value = ReadField(classType, fieldType.DebugType, fieldType.ClassRef, (attr != null));
                        if (fieldProp != null) { debugInformation.PopDebugOffset(); }
                        if (fieldProp != null && fieldType.DebugType == EbxFieldType.Delegate && !(fieldProp.PropertyType == typeof(TypeRef)))
                        {
                            // SDK delegate properties can't hold the function reference, so it is kept on the side
                            EbxUnknownFieldStore.Add(obj, fieldType, value);
                        }
                        else if (fieldProp != null)
                        {
                            try { fieldProp.SetValue(obj, value); }
                            catch (Exception) { }
                        }
                        else
                        {
                            // Shared type descriptors can contain fields which are missing from the SDK
                            // Keep the instance's decoded value attached so a RIFF save doesn't zero that field
                            EbxUnknownFieldStore.Add(obj, fieldType, value);
                        }
                    }
                }
            }

            Position = startOffset + classType.Size;

            Pad(classType.Alignment);

            return null;
        }

        internal override object ReadClass(EbxClassMetaAttribute classMeta, object obj, Type objType, long startOffset)
        {
            if (obj == null)
            {
                Position += classMeta.Size;
                while (Position % classMeta.Alignment != 0)
                    Position++;
                return null;
            }

            if (objType.BaseType != typeof(object))
            {
                ReadClass(objType.BaseType.GetCustomAttribute<EbxClassMetaAttribute>(), obj, objType.BaseType, startOffset);
            }

            PropertyInfo[] pis = objType.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            foreach (PropertyInfo pi in pis)
            {
                if (pi.GetCustomAttribute<IsTransientAttribute>() != null)
                    continue;

                IsReferenceAttribute attr = pi.GetCustomAttribute<IsReferenceAttribute>();
                EbxFieldMetaAttribute fieldMeta = pi.GetCustomAttribute<EbxFieldMetaAttribute>();

                Position = startOffset + fieldMeta.Offset;
                if (fieldMeta.Type == EbxFieldType.Array)
                {
                    int arrayOffset = ReadInt();


                    EbxArray array = arrays.Find(a => a.Offset == Position - 4 - dataStartOffset + arrayOffset);

                    long arrayPos = Position;
                    Position = array.Offset + dataStartOffset;

                    // @temp: since constructors can add elements to an array, need to clear
                    //        before attempting to read in new elements

                    pi?.GetValue(obj).GetType().GetMethod("Clear").Invoke(pi.GetValue(obj), new object[] { });

                    // read in array elements
                    for (int i = 0; i < array.Count; i++)
                    {
                        object value = ReadField(fieldMeta.ArrayType, fieldMeta.BaseType, (attr != null));
                        pi?.GetValue(obj).GetType().GetMethod("Add").Invoke(pi.GetValue(obj), new object[] { value });
                    }
                    Position = arrayPos;
                }
                else
                {
                    object value = ReadField(fieldMeta.Type, pi.PropertyType, (attr != null));
                    pi?.SetValue(obj, value);
                }
            }

            while (Position - startOffset != classMeta.Size)
                Position++;

            return null;
        }

        internal bool IsArray(ushort fieldType)
        {
            return (fieldType & 0xF) == 4;
        }

        internal override string ReadString(uint offset)
        {
            if (offset == uint.MaxValue)
            {
                return string.Empty;
            }

            long pos = Position;
            Position += offset - 4;

            string retStr = ReadNullTerminatedString();
            Position = pos;

            return retStr;
        }

        internal override TypeRef ReadTypeRef()
        {
            uint type = ReadUInt();
            Position += 4;
            if (type == 0)
            {
                return new TypeRef();
            }

            // (always?) primitive type
            if ((type & 0x80000000) != 0)
            {
                type &= ~0x80000000;
                EbxFieldType valuetype = (EbxFieldType)((type >> 5) & 0x1F);
                return new TypeRef(valuetype.ToString());
            }
            else
            {
                int classRef = (int)(type >> 2);
                int unkVal = (int)(type & 3);
                Guid? classGuid = classGuids[classRef];
                if (classGuid.HasValue)
                {
                    return new TypeRef(classGuid.Value);
                }
                else
                {
                    return new TypeRef();
                }
            }
        }

        internal override PointerRef ReadPointerRef(bool dontRefCount)
        {
            int index = ReadInt();

            if (index == 0)
            {
                return new PointerRef();
            }
            else if ((index & 1) == 1)
            {
                return new PointerRef(imports[index >> 1]);
            }
            else
            {
                long pointerDataOffset = Position - 4 + index - dataStartOffset;
                int dataOffset = dataOffsets.IndexOf((uint)pointerDataOffset);

                if (!dontRefCount)
                {
                    refCounts[dataOffset]++;
                }

                return new PointerRef(objects[dataOffset]);
            }
        }

        internal override BoxedValueRef ReadBoxedValueRef()
        {
            uint type = ReadUInt();
            Position += 4;
            long valueOffset = ReadLong();
            long curPos = Position;
            try
            {
                if (type == 0)
                {
                    return new BoxedValueRef();
                }

                // links and lists name their type by a class entry (a list by the item type's array GUID)
                Guid typeGuid = Guid.Empty;
                if ((type & 0x80000000) == 0 && (type >> 2) < classGuids.Count)
                {
                    typeGuid = classGuids[(int)(type >> 2)];
                }

                long offsetToLookup = Position - 8 + valueOffset - dataStartOffset;

                int boxedValueIndex = boxedValues.FindIndex(boxVal => boxVal.Offset == offsetToLookup);
                if (boxedValueIndex == -1)
                {
                    return new BoxedValueRef();
                }

                EbxBoxedValue boxedValue = boxedValues[boxedValueIndex];
                EbxFieldType boxedValuetype = (EbxFieldType)((boxedValue.Type >> 5) & 0x1F);
                EbxFieldCategory boxedValuecategory = (EbxFieldCategory)((boxedValue.Type >> 1) & 0xF);

                Position = offsetToLookup + dataStartOffset;

                if (boxedValuecategory == EbxFieldCategory.ArrayType)
                {
                    // the boxed entry names the item type and the item class (none for plain values and links)
                    int arrValueOffset = ReadInt();
                    Position += arrValueOffset - 8;
                    uint arrayCount = ReadUInt();

                    Type itemType = GetBoxedItemType(boxedValuetype, boxedValue.ClassRef);
                    IList list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(itemType));
                    for (int i = 0; i < arrayCount; i++)
                    {
                        object item = ReadField(null, boxedValuetype, boxedValue.ClassRef, false);
                        if (boxedValuetype == EbxFieldType.Enum)
                        {
                            item = Enum.ToObject(itemType, item);
                        }
                        list.Add(item);

                        if (boxedValuetype == EbxFieldType.Pointer || boxedValuetype == EbxFieldType.CString)
                        {
                            Pad(8);
                        }
                    }
                    return new BoxedValueRef(list, EbxFieldType.Array, boxedValuetype, boxedValuecategory, typeGuid);
                }

                object value = ReadField(null, boxedValuetype, boxedValue.ClassRef);
                if (boxedValuetype == EbxFieldType.Enum)
                {
                    object tmpValue = value;
                    EbxClass enumClass = GetClass(null, boxedValue.ClassRef);
                    value = Enum.Parse(GetType(enumClass), tmpValue.ToString());
                }

                return new BoxedValueRef(value, boxedValuetype, EbxFieldType.Inherited, boxedValuecategory, typeGuid);
            }
            finally
            {
                Position = curPos;
            }
        }
        private Type GetBoxedItemType(EbxFieldType itemType, ushort classRef)
        {
            switch (itemType)
            {
                case EbxFieldType.Struct:
                case EbxFieldType.Enum:
                    {
                        Type type = GetType(GetClass(null, classRef));
                        if (type == null)
                        {
                            throw new InvalidDataException($"Boxed list item class {classRef} is not in the SDK");
                        }
                        return type;
                    }
                case EbxFieldType.Pointer: return typeof(PointerRef);
                case EbxFieldType.CString: return typeof(CString);
                case EbxFieldType.String: return typeof(string);
                case EbxFieldType.FileRef: return typeof(FileRef);
                case EbxFieldType.TypeRef:
                case EbxFieldType.Delegate: return typeof(TypeRef);
                case EbxFieldType.ResourceRef: return typeof(ResourceRef);
                case EbxFieldType.BoxedValueRef: return typeof(BoxedValueRef);
                case EbxFieldType.Boolean: return typeof(bool);
                case EbxFieldType.Int8: return typeof(sbyte);
                case EbxFieldType.UInt8: return typeof(byte);
                case EbxFieldType.Int16: return typeof(short);
                case EbxFieldType.UInt16: return typeof(ushort);
                case EbxFieldType.Int32: return typeof(int);
                case EbxFieldType.UInt32: return typeof(uint);
                case EbxFieldType.Int64: return typeof(long);
                case EbxFieldType.UInt64: return typeof(ulong);
                case EbxFieldType.Float32: return typeof(float);
                case EbxFieldType.Float64: return typeof(double);
                case EbxFieldType.Guid: return typeof(Guid);
                case EbxFieldType.Sha1: return typeof(Sha1);
                default: throw new InvalidDataException($"Unhandled boxed list item type: {itemType}");
            }
        }
    }
}
