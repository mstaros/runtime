// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// ===========================================================================
// File: asynccontinuations.cpp
//

// ===========================================================================
// This file contains the manager for creating new dynamic async continuation types.
// ===========================================================================
//

#include "common.h"
#include "asynccontinuations.h"
#include "dynamicmethod.h"
#include "field.h"
#ifdef FEATURE_METADATA_UPDATER
#include "encee.h"
#endif

#ifndef DACCESS_COMPILE

extern "C" void QCALLTYPE AsyncHelpers_GetCheckpointStaticReference(FieldDesc* field, QCall::ObjectHandleOnStack result)
{
    QCALL_CONTRACT;
    BEGIN_QCALL;
    GCX_COOP();

    // Read only already-published GC storage. The reflection getter can start, or wait for, the .cctor.
    // The managed caller holds the RtFieldInfo (and therefore its loader allocator) across this call.
    if (field != nullptr && field->IsStatic() && !field->IsThreadStatic() && !field->IsRVA() &&
        field->GetFieldType() == ELEMENT_TYPE_CLASS)
    {
        MethodTable* owner = field->GetEnclosingMethodTable();
        if (!owner->HasInstantiation() && !owner->IsInitError() &&
            (owner->IsClassInited() || owner->GetAuxiliaryData()->IsStaticDataAllocated()))
        {
            const BYTE* address = nullptr;
#ifdef FEATURE_METADATA_UPDATER
            if (field->IsEnCNew())
            {
                auto* module = static_cast<EditAndContinueModule*>(field->GetModule());
                address = module->ResolveField(NULL, static_cast<EnCFieldDesc*>(field));
            }
            else
#endif
            {
                BYTE* base = owner->GetGCStaticsBasePointer();
                if (base != nullptr)
                    address = base + field->GetOffset();
            }
            if (address != nullptr)
                result.Set(ObjectToOBJECTREF(VolatileLoad(reinterpret_cast<Object* const*>(address))));
        }
    }

    END_QCALL;
}

extern "C" INT32 QCALLTYPE AsyncHelpers_GetCheckpointPublicationStateForTesting(MethodDesc* method)
{
    QCALL_CONTRACT;
    INT32 result = 0;
    BEGIN_QCALL;
    if (method == nullptr || !method->IsLCGMethod())
        COMPlusThrow(kNotSupportedException);
    // Ordinary LCG methods have no async pair; variant lookup requires an async thunk.
    MethodDesc* body = method->IsAsyncMethod() ? method :
        method->IsAsyncThunkMethod() ? method->GetAsyncVariantNoCreate() : nullptr;
    // Observe without preparing code: the test must enter during the publication gap.
    if (body != nullptr && body->IsLCGMethod())
        result = body->AsDynamicMethodDesc()->GetLCGMethodResolver()->GetCheckpointPublicationStateForTesting();
    END_QCALL;
    return result;
}

#ifdef TARGET_AMD64
// The primitive type a signature's CorInfoType names; null for any other type.
static TypeHandle CheckpointPrimitiveType(CorInfoType type)
{
    CorElementType element;
    switch (type)
    {
        case CORINFO_TYPE_BOOL:       element = ELEMENT_TYPE_BOOLEAN; break;
        case CORINFO_TYPE_CHAR:       element = ELEMENT_TYPE_CHAR; break;
        case CORINFO_TYPE_BYTE:       element = ELEMENT_TYPE_I1; break;
        case CORINFO_TYPE_UBYTE:      element = ELEMENT_TYPE_U1; break;
        case CORINFO_TYPE_SHORT:      element = ELEMENT_TYPE_I2; break;
        case CORINFO_TYPE_USHORT:     element = ELEMENT_TYPE_U2; break;
        case CORINFO_TYPE_INT:        element = ELEMENT_TYPE_I4; break;
        case CORINFO_TYPE_UINT:       element = ELEMENT_TYPE_U4; break;
        case CORINFO_TYPE_LONG:       element = ELEMENT_TYPE_I8; break;
        case CORINFO_TYPE_ULONG:      element = ELEMENT_TYPE_U8; break;
        case CORINFO_TYPE_NATIVEINT:  element = ELEMENT_TYPE_I; break;
        case CORINFO_TYPE_NATIVEUINT: element = ELEMENT_TYPE_U; break;
        case CORINFO_TYPE_FLOAT:      element = ELEMENT_TYPE_R4; break;
        case CORINFO_TYPE_DOUBLE:     element = ELEMENT_TYPE_R8; break;
        default:                      return TypeHandle();
    }
    return TypeHandle(CoreLibBinder::GetElementType(element));
}
#endif

extern "C" void QCALLTYPE AsyncHelpers_GetCheckpointInfoForTesting(
    MethodDesc* method, INT32 state, intptr_t expectedResume, QCall::ObjectHandleOnStack schema,
    QCall::ObjectHandleOnStack keepAlive, QCall::ObjectHandleOnStack slotTypes, QCall::ObjectHandleOnStack awaitedType,
    intptr_t* continuationType, intptr_t* resumeInfo, intptr_t* methodContext, intptr_t* classContext, INT32* sharedCode)
{
    QCALL_CONTRACT;
    BEGIN_QCALL;
#ifndef TARGET_AMD64
    COMPlusThrow(kPlatformNotSupportedException);
#else
    // The lambda permits a non-owner probe to return without bypassing END_QCALL.
    [&]() {
        *continuationType = 0;
        *resumeInfo = 0;
        *methodContext = 0;
        *classContext = 0;
        *sharedCode = 0;
        if (method == nullptr)
            COMPlusThrowNonLocalized(kNotSupportedException, W("Checkpoint lookup has no method."));
        // A metadata method's async body may not exist in a fresh process.
        // Creating and preparing it must not invoke its pre-await instructions.
        MethodDesc* body = method->IsAsyncMethod() ? method :
            method->IsAsyncThunkMethod()
                ? (method->IsLCGMethod() ? method->GetAsyncVariantNoCreate() : method->GetAsyncVariant())
                : nullptr;
        if (body == nullptr)
        {
            if (expectedResume != 0) return;
            COMPlusThrowNonLocalized(kNotSupportedException, W("Checkpoint method has no async body."));
        }

        // Shared generic code is compiled once for its canonical form, and its checkpoint metadata
        // belongs to that body. The hidden generic context a caller passes names the exact
        // instantiation of the async variant, which the lookup without an instantiation argument returns.
        MethodDesc* exact = (method->IsAsyncThunkMethod() && !method->IsLCGMethod())
            ? method->GetAsyncVariant(/*allowInstParam*/ FALSE) : body;
        if (body->IsInstantiatingStub())
            body = body->GetWrappedMethodDesc();
        body->PrepareInitialCode();
        LCGMethodResolver* resolver = body->IsLCGMethod()
            ? body->AsDynamicMethodDesc()->GetLCGMethodResolver() : nullptr;
        AsyncContinuationsManager* manager = body->GetLoaderAllocator()->GetAsyncContinuationsManagerIfExists();
        const BYTE* bytes = resolver != nullptr ? resolver->GetAsyncCheckpointInfo()
            : manager != nullptr ? manager->LookupCheckpointInfoForTesting(body, body->GetNativeCode()) : nullptr;
        if (bytes == nullptr)
        {
            if (expectedResume != 0) return;
            COMPlusThrowNonLocalized(kNotSupportedException, W("Checkpoint method has no checkpoint metadata."));
        }
        const auto* info = reinterpret_cast<const CORINFO_AsyncCheckpointInfo*>(bytes);
        if (info->Version != 6 || info->CodeAddress != reinterpret_cast<void*>(body->GetNativeCode()) ||
            info->LayoutBytes > 1024 * 1024 || info->NumStates > 65536)
            COMPlusThrowNonLocalized(kNotSupportedException, W("Checkpoint metadata has another version, code address or size."));

        // Establish ownership before interpreting the caller's state number.
        if (expectedResume != 0)
        {
            uintptr_t begin = reinterpret_cast<uintptr_t>(info->ResumeInfos);
            uintptr_t address = static_cast<uintptr_t>(expectedResume);
            if (address < begin || (address - begin) / sizeof(CORINFO_AsyncResumeInfo) >= info->NumStates ||
                (address - begin) % sizeof(CORINFO_AsyncResumeInfo) != 0)
                return;
        }
        if (state < 0 || static_cast<uint32_t>(state) >= info->NumStates)
            COMPlusThrowNonLocalized(kNotSupportedException, W("Checkpoint state is outside the method's states."));

        const BYTE* cursor = bytes + sizeof(*info);
        const BYTE* end = cursor + info->LayoutBytes;
        const CORINFO_AsyncCheckpointFrame* frame = nullptr;
        while (static_cast<size_t>(end - cursor) >= sizeof(CORINFO_AsyncCheckpointFrame))
        {
            const auto* candidate = reinterpret_cast<const CORINFO_AsyncCheckpointFrame*>(cursor);
            cursor += sizeof(*candidate);
            if (candidate->NumSlots > static_cast<size_t>(end - cursor) / sizeof(CORINFO_AsyncCheckpointSlot))
                COMPlusThrowNonLocalized(kNotSupportedException, W("Checkpoint metadata is truncated."));
            if (candidate->State == static_cast<uint32_t>(state))
            {
                if (frame != nullptr)
                    COMPlusThrowNonLocalized(kNotSupportedException, W("Checkpoint metadata records a state twice."));
                frame = candidate;
            }
            cursor += candidate->NumSlots * sizeof(CORINFO_AsyncCheckpointSlot);
        }
        if (cursor != end)
            COMPlusThrowNonLocalized(kNotSupportedException, W("Checkpoint metadata is truncated."));
        if (frame == nullptr)
            COMPlusThrowNonLocalized(kNotSupportedException, W("Checkpoint state has no frame record."));
        if (frame->AwaitILOffset == UINT32_MAX)
        {
            SString message(SString::Literal, W("Checkpoint frame has no await IL offset: "));
            message.AppendUTF8(body->GetName());
            message.AppendPrintf(" state %d of %u, result kind %u, result type %u.",
                state, info->NumStates, frame->ResultKind, frame->ResultType);
            COMPlusThrowNonLocalized(kNotSupportedException, message.GetUnicode());
        }
        if (info->ResumeInfos[state].Resume == 0 || info->ResumeInfos[state].DiagnosticIP == 0)
            COMPlusThrowNonLocalized(kNotSupportedException, W("Checkpoint state has no resume or diagnostic address."));

        // A root IL offset shared by several inlined awaits is ambiguous in this proof.
        for (cursor = bytes + sizeof(*info); cursor < end;)
        {
            const auto* candidate = reinterpret_cast<const CORINFO_AsyncCheckpointFrame*>(cursor);
            if (candidate != frame && candidate->AwaitILOffset == frame->AwaitILOffset)
                COMPlusThrowNonLocalized(kNotSupportedException, W("Checkpoint frame shares its await IL offset with another suspension."));
            cursor += sizeof(*candidate) + candidate->NumSlots * sizeof(CORINFO_AsyncCheckpointSlot);
        }

        {
            GCX_COOP();
            OBJECTREF resolverObject = resolver != nullptr
                ? resolver->GetManagedResolver() : body->GetMethodTable()->GetManagedClassObject();
            if (resolverObject == NULL)
                COMPlusThrowNonLocalized(kNotSupportedException, W("Checkpoint method has no managed owner."));
            keepAlive.Set(resolverObject);

            I4ARRAYREF array = (I4ARRAYREF)AllocatePrimitiveArray(ELEMENT_TYPE_I4, 11 + frame->NumSlots * 7);
            INT32* values = array->GetDirectPointerToNonObjectElements();
            values[0] = 6;
            values[1] = frame->State;
            values[2] = frame->Flags;
            values[3] = frame->DataSize;
            values[4] = frame->KeepAliveOffset;
            values[5] = frame->ResultKind;
            values[6] = frame->NumSlots;
            values[7] = frame->AwaitILOffset;
            values[8] = static_cast<INT32>(info->ConfigHash);
            values[9] = static_cast<INT32>(info->ConfigHash >> 32);
            values[10] = info->Reserved == 2 ? 1 : 0;
            const auto* slots = reinterpret_cast<const CORINFO_AsyncCheckpointSlot*>(frame + 1);
            for (uint32_t i = 0; i < frame->NumSlots; i++)
            {
                values[11 + i * 7] = slots[i].Offset;
                values[12 + i * 7] = slots[i].Kind;
                values[13 + i * 7] = slots[i].ILNumber;
                values[14 + i * 7] = slots[i].IsExact;
                values[15 + i * 7] = slots[i].Origin;
                values[16 + i * 7] = slots[i].FieldOffset;
                values[17 + i * 7] = slots[i].Size;
            }
            schema.Set(array);

            PTRARRAYREF types = (PTRARRAYREF)AllocateObjectArray(frame->NumSlots, CoreLibBinder::GetClass(CLASS__TYPE));
            GCPROTECT_BEGIN(types);
            for (uint32_t i = 0; i < frame->NumSlots; i++)
            {
                // A reference slot's class, or a struct slot's type; a primitive value has none.
                if (slots[i].Kind == 2 || ((slots[i].Kind == 4 || slots[i].Kind == 5) && slots[i].ClassHandle != nullptr))
                {
                    TypeHandle handle = slots[i].ClassHandle == nullptr ? TypeHandle(g_pObjectClass)
                        : TypeHandle::FromPtr(slots[i].ClassHandle);
                    OBJECTREF type = handle.GetManagedClassObject();
                    types->SetAt(i, type);
                }
            }
            slotTypes.Set(types);
            GCPROTECT_END();

            // The exact type a kind-2 await produces, as the JIT read it from the call's signature.
            // Shared generic code may report __Canon; managed restore decides where that is acceptable.
            if (frame->ResultKind == 2)
            {
                TypeHandle result = frame->ResultClass != nullptr ? TypeHandle::FromPtr(frame->ResultClass)
                    : CheckpointPrimitiveType(static_cast<CorInfoType>(frame->ResultType));
                if (result.IsNull())
                    COMPlusThrowNonLocalized(kNotSupportedException, W("Checkpoint frame's awaited result type is unknown."));
                awaitedType.Set(result.GetManagedClassObject());
            }
        }
        *continuationType = reinterpret_cast<intptr_t>(frame->ContinuationClass);
        *resumeInfo = reinterpret_cast<intptr_t>(&info->ResumeInfos[state]);
        *methodContext = reinterpret_cast<intptr_t>(exact);
        *classContext = reinterpret_cast<intptr_t>(exact->GetMethodTable());
        *sharedCode = body->IsSharedByGenericInstantiations() ? 1 : 0;
    }();
#endif
    END_QCALL;
}

AsyncContinuationsManager::AsyncContinuationsManager(LoaderAllocator* allocator)
    : m_allocator(allocator)
{
    LIMITED_METHOD_CONTRACT;

    m_layoutsLock.Init(CrstAsyncContinuations);
    LockOwner lock = {&m_layoutsLock, IsOwnerOfCrst};
    m_layouts.Init(16, &lock, m_allocator->GetLowFrequencyHeap());
}

// Publish immutable metadata before installing native code. Readers select only the
// entry whose code address is installed on this MethodDesc, so a losing compilation
// cannot supply another compilation's frame layout. Entries live with the allocator.
void AsyncContinuationsManager::RecordCheckpointInfoForTesting(MethodDesc* method, PCODE code, const BYTE* bytes)
{
    LIMITED_METHOD_CONTRACT;
    const auto* info = reinterpret_cast<const CORINFO_AsyncCheckpointInfo*>(bytes);
    if (info->Version != 6 || info->LayoutBytes > 1024 * 1024 ||
        info->CodeAddress != reinterpret_cast<void*>(code))
        return;

    size_t size = sizeof(*info) + info->LayoutBytes;
    CheckpointInfoEntry* entry = m_allocator->GetLowFrequencyHeap()->AllocMem_NoThrow(
        S_SIZE_T(sizeof(CheckpointInfoEntry)) + S_SIZE_T(size)).cast<CheckpointInfoEntry*>();
    if (entry == nullptr)
        return; // An unavailable proof schema is rejected; normal execution still works.
    entry->Method = method;
    entry->CodeAddress = code;
    memcpy(entry + 1, bytes, size);
    CrstHolder lock(&m_layoutsLock);
    entry->Next = m_checkpointInfos;
    m_checkpointInfos = entry;
}

const BYTE* AsyncContinuationsManager::LookupCheckpointInfoForTesting(MethodDesc* method, PCODE code)
{
    LIMITED_METHOD_CONTRACT;
    CrstHolder lock(&m_layoutsLock);
    for (CheckpointInfoEntry* entry = m_checkpointInfos; entry != nullptr; entry = entry->Next)
    {
        if (entry->Method == method && entry->CodeAddress == code)
            return reinterpret_cast<const BYTE*>(entry + 1);
    }
    return nullptr;
}

void AsyncContinuationsManager::NotifyUnloadingClasses()
{
#ifdef PROFILING_SUPPORTED
    if (!CORProfilerTrackClasses())
    {
        return;
    }

    EEHashTableIteration iter;
    m_layouts.IterateStart(&iter);
    while (m_layouts.IterateNext(&iter))
    {
        MethodTable* pMT = (MethodTable*)m_layouts.IterateGetValue(&iter);
        ClassLoader::NotifyUnload(pMT, true);
        ClassLoader::NotifyUnload(pMT, false);
    }
#endif // PROFILING_SUPPORTED
}

EEClass* AsyncContinuationsManager::GetOrCreateSingletonSubContinuationEEClass()
{
    if (g_singletonContinuationEEClass != NULL)
        return g_singletonContinuationEEClass;

    return CreateSingletonSubContinuationEEClass();
}

EEClass* AsyncContinuationsManager::CreateSingletonSubContinuationEEClass()
{
    AllocMemTracker amTracker;

    Module* spc = SystemDomain::SystemModule();
    LoaderAllocator* allocator = SystemDomain::GetGlobalLoaderAllocator();

    EEClass* pClass = EEClass::CreateMinimalClass(allocator->GetHighFrequencyHeap(), &amTracker);

    MethodTable* pMT = CreateNewContinuationMethodTable(0, NULL, pClass, allocator, spc, &amTracker);

    pClass->SetMethodTable(pMT);

#ifdef _DEBUG
    pClass->SetDebugClassName("Continuation");
    pMT->SetDebugClassName("Continuation");
#endif

    if (InterlockedCompareExchangeT(&g_singletonContinuationEEClass, pClass, NULL) == NULL)
    {
        amTracker.SuppressRelease();
    }

    return g_singletonContinuationEEClass;
}

template<typename TFunc>
static bool EnumerateRunsOfObjRefs(unsigned size, const bool* objRefs, TFunc func)
{
    const bool* objRefsEnd = objRefs + (size + (TARGET_POINTER_SIZE - 1)) / TARGET_POINTER_SIZE;
    const bool* start = objRefs;
    while (start < objRefsEnd)
    {
        while (start < objRefsEnd && !*start)
            start++;

        if (start >= objRefsEnd)
            return true;

        const bool* end = start;
        while (end < objRefsEnd && *end)
            end++;

        if (!func((start - objRefs) * TARGET_POINTER_SIZE, end - start))
            return false;

        start = end;
    }

    return true;
}

MethodTable* AsyncContinuationsManager::CreateNewContinuationMethodTable(
    unsigned dataSize,
    const bool* objRefs,
    EEClass* pClass,
    LoaderAllocator* allocator,
    Module* loaderModule,
    AllocMemTracker* pamTracker)
{
    STANDARD_VM_CONTRACT;

    MethodTable* pParentClass = CoreLibBinder::GetClass(CLASS__CONTINUATION);

    if (g_pContinuationClassIfSubTypeCreated.Load() == NULL)
    {
        g_pContinuationClassIfSubTypeCreated.Store(pParentClass);
    }

    DWORD numVirtuals = pParentClass->GetNumVirtuals();

    size_t cbMT = sizeof(MethodTable);
    cbMT += MethodTable::GetNumVtableIndirections(numVirtuals) * sizeof(MethodTable::VTableIndir_t);

    unsigned numObjRefRuns = 0;
    EnumerateRunsOfObjRefs(dataSize, objRefs, [&](size_t start, size_t count)
    {
        numObjRefRuns++;
        return true;
    });

    unsigned numParentPointerSeries = 0;
    if (pParentClass->ContainsGCPointers())
        numParentPointerSeries = static_cast<unsigned>(CGCDesc::GetCGCDescFromMT(pParentClass)->GetNumSeries());

    unsigned numPointerSeries = numParentPointerSeries + numObjRefRuns;

    size_t cbGC = numPointerSeries == 0 ? 0 : CGCDesc::ComputeSize(numPointerSeries);

    BYTE* pMemory = (BYTE*)pamTracker->Track(allocator->GetHighFrequencyHeap()->AllocMem(S_SIZE_T(cbGC) + S_SIZE_T(cbMT)));

    unsigned startOfDataInInstance = AlignUp(pParentClass->GetNumInstanceFieldBytes(), TARGET_POINTER_SIZE);
    unsigned startOfDataInObject = OBJECT_SIZE + startOfDataInInstance;

    MethodTable* pMT = (MethodTable*)(pMemory + cbGC);
    pMT->AllocateAuxiliaryData(allocator, loaderModule, pamTracker, MethodTableStaticsFlags::None);
    pMT->SetParentMethodTable(pParentClass);
    pMT->SetLoaderAllocator(allocator);
    pMT->SetModule(pParentClass->GetModule());
    pMT->SetNumVirtuals(static_cast<WORD>(numVirtuals));
    pMT->SetClass(pClass);
    pMT->SetBaseSize(OBJECT_BASESIZE + startOfDataInInstance + dataSize);

    if (numPointerSeries > 0)
    {
        pMT->SetContainsGCPointers();
        CGCDesc::Init(pMT, numPointerSeries);
        CGCDescSeries* pSeries = CGCDesc::GetCGCDescFromMT(pMT)->GetLowestSeries();

        // Write GC runs. In memory they must be descending by offset, so we
        // enumerate forwards but write them from the end.
        unsigned curIndex = numPointerSeries;
        CGCDescSeries* pParentSeries = CGCDesc::GetCGCDescFromMT(pParentClass)->GetLowestSeries();
        for (unsigned i = numParentPointerSeries; i--;)
        {
            curIndex--;
            pSeries[curIndex].SetSeriesSize((pParentSeries[i].GetSeriesSize() + pParentClass->GetBaseSize()) - pMT->GetBaseSize());
            pSeries[curIndex].SetSeriesOffset(pParentSeries[i].GetSeriesOffset());
        }

        auto writeSeries = [&](size_t start, size_t count) {
            curIndex--;
            pSeries[curIndex].SetSeriesSize((count * TARGET_POINTER_SIZE) - pMT->GetBaseSize());
            pSeries[curIndex].SetSeriesOffset(startOfDataInObject + start);
            return true;
            };
        EnumerateRunsOfObjRefs(dataSize, objRefs, writeSeries);

        _ASSERTE(curIndex == 0);
    }

    pMT->SetClassInited();
    INDEBUG(pMT->GetAuxiliaryDataForWrite()->SetIsPublished());

    return pMT;
}

MethodTable* AsyncContinuationsManager::LookupOrCreateContinuationMethodTable(unsigned dataSize, const bool* objRefs, Module* loaderModule)
{
    STANDARD_VM_CONTRACT;

    ContinuationLayoutKeyData keyData(dataSize, objRefs);
    {
        CrstHolder lock(&m_layoutsLock);
        MethodTable* lookupResult;
        if (m_layouts.GetValue(ContinuationLayoutKey(&keyData), (HashDatum*)&lookupResult))
        {
            return lookupResult;
        }
    }

#ifdef FEATURE_EVENT_TRACE
    UINT32 typeLoad = ETW::TypeSystemLog::TypeLoadBegin();
#endif

    AllocMemTracker amTracker;
    MethodTable* pNewMT = CreateNewContinuationMethodTable(
        dataSize,
        objRefs,
        GetOrCreateSingletonSubContinuationEEClass(),
        m_allocator,
        loaderModule,
        &amTracker);

#ifdef DEBUG
    StackSString debugName;
    PrintContinuationName(
        pNewMT,
        [&](LPCSTR str, LPCWSTR wstr) { debugName.AppendUTF8(str); },
        [&](unsigned num) { debugName.AppendPrintf("%u", num); });
    const char* debugNameUTF8 = debugName.GetUTF8();
    size_t len = strlen(debugNameUTF8) + 1;
    char* name = (char*)amTracker.Track(m_allocator->GetHighFrequencyHeap()->AllocMem(S_SIZE_T(len)));
    strcpy_s(name, len, debugNameUTF8);
    pNewMT->SetDebugClassName(name);
#endif

    MethodTable* pReturnedMT = pNewMT;
    {
        CrstHolder lock(&m_layoutsLock);
        MethodTable* lookupResult;
        if (m_layouts.GetValue(ContinuationLayoutKey(&keyData), (HashDatum*)&lookupResult))
        {
            pReturnedMT = lookupResult;
        }
        else
        {
            m_layouts.InsertValue(ContinuationLayoutKey(pNewMT), pNewMT);
        }
    }

    if (pReturnedMT == pNewMT)
    {
        amTracker.SuppressRelease();

        ClassLoader::NotifyLoad(TypeHandle(pNewMT));
    }

#ifdef FEATURE_EVENT_TRACE
    if (ETW_EVENT_ENABLED(MICROSOFT_WINDOWS_DOTNETRUNTIME_PROVIDER_DOTNET_Context, TypeLoadStop))
    {
        ETW::TypeSystemLog::TypeLoadEnd(typeLoad, TypeHandle(pReturnedMT), CLASS_LOADED);
    }
#endif

    return pReturnedMT;
}

ContinuationLayoutKey::ContinuationLayoutKey(MethodTable* pMT)
    : Data(reinterpret_cast<uintptr_t>(pMT) | 1)
{
}

ContinuationLayoutKey::ContinuationLayoutKey(ContinuationLayoutKeyData* pData)
    : Data(reinterpret_cast<uintptr_t>(pData))
{
}

EEHashEntry_t* ContinuationLayoutKeyHashTableHelper::AllocateEntry(ContinuationLayoutKey key, BOOL bDeepCopy, AllocationHeap heap)
{
    CONTRACTL
    {
        WRAPPER(THROWS);
        WRAPPER(GC_NOTRIGGER);
        INJECT_FAULT(return FALSE;);
    }
    CONTRACTL_END

    EEHashEntry_t* pEntry = (EEHashEntry_t*)new (nothrow) BYTE[SIZEOF_EEHASH_ENTRY + sizeof(ContinuationLayoutKey)];
    if (pEntry == NULL)
        return NULL;
    memcpy(pEntry->Key, &key, sizeof(ContinuationLayoutKey));
    return pEntry;
}

void ContinuationLayoutKeyHashTableHelper::DeleteEntry(EEHashEntry_t *pEntry, AllocationHeap heap)
{
    LIMITED_METHOD_CONTRACT;

    delete [] (BYTE*) pEntry;
}

static CGCDescSeries* NextSeriesInData(CGCDescSeries* curSeries, CGCDescSeries* lowestSeries)
{
    while (curSeries >= lowestSeries && curSeries->GetSeriesOffset() < OFFSETOF__CORINFO_Continuation__data)
    {
        curSeries--;
    }

    return curSeries;
}

BOOL ContinuationLayoutKeyHashTableHelper::CompareKeys(EEHashEntry_t *pEntry, ContinuationLayoutKey key)
{
    LIMITED_METHOD_CONTRACT;
    ContinuationLayoutKey storedKey;
    memcpy(&storedKey, pEntry->Key, sizeof(ContinuationLayoutKey));

    _ASSERTE((storedKey.Data & 1) != 0); // Always stores a MethodTable* as key
    _ASSERTE((key.Data & 1) == 0); // Always uses ContinuationLayoutKeyData* as lookup key

    MethodTable* left = reinterpret_cast<MethodTable*>(storedKey.Data ^ 1);
    ContinuationLayoutKeyData* right = reinterpret_cast<ContinuationLayoutKeyData*>(key.Data);
    if (left->GetBaseSize() != (OBJHEADER_SIZE + OFFSETOF__CORINFO_Continuation__data + right->DataSize))
        return FALSE;

    // Now compare GC pointer series.
    CGCDesc* gc = CGCDesc::GetCGCDescFromMT(left);
    CGCDescSeries* curSeries = gc->GetHighestSeries();
    CGCDescSeries* lowestSeries = gc->GetLowestSeries();

    // Skip ahead to first series inside the data region.
    curSeries = NextSeriesInData(curSeries, lowestSeries);

    // Now verify that the series in the data match the bitmap.
    auto compare = [=, &curSeries](size_t offset, size_t count)
        {
            if (curSeries < lowestSeries)
                return false;

            if (OFFSETOF__CORINFO_Continuation__data + offset != curSeries->GetSeriesOffset())
                return false;

            if (count * TARGET_POINTER_SIZE != curSeries->GetSeriesSize() + left->GetBaseSize())
                return false;

            curSeries--;
            return true;
        };

    if (!EnumerateRunsOfObjRefs(right->DataSize, right->ObjRefs, compare))
    {
        return false;
    }

    // Finally verify that we ran out of GC pointers simultaneously.
    return curSeries + 1 == lowestSeries;
}

DWORD ContinuationLayoutKeyHashTableHelper::Hash(ContinuationLayoutKey key)
{
    DWORD dwHash = 5381;

    if ((key.Data & 1) != 0)
    {
        MethodTable* pMT = reinterpret_cast<MethodTable*>(key.Data ^ 1);
        CGCDesc* gc = CGCDesc::GetCGCDescFromMT(pMT);
        CGCDescSeries* curSeries = gc->GetHighestSeries();
        CGCDescSeries* lowestSeries = gc->GetLowestSeries();

        // Skip ahead to first series inside the data region.
        curSeries = NextSeriesInData(curSeries, lowestSeries);

        dwHash = ((dwHash << 5) + dwHash) ^ (pMT->GetBaseSize() - (OBJHEADER_SIZE + OFFSETOF__CORINFO_Continuation__data));
        while (curSeries >= lowestSeries)
        {
            dwHash = ((dwHash << 5) + dwHash) ^ (unsigned)(curSeries->GetSeriesOffset() - OFFSETOF__CORINFO_Continuation__data);
            dwHash = ((dwHash << 5) + dwHash) ^ (unsigned)((curSeries->GetSeriesSize() + pMT->GetBaseSize()) / TARGET_POINTER_SIZE);
            curSeries--;
        }
    }
    else
    {
        ContinuationLayoutKeyData* keyData = reinterpret_cast<ContinuationLayoutKeyData*>(key.Data);

        dwHash = ((dwHash << 5) + dwHash) ^ keyData->DataSize;
        EnumerateRunsOfObjRefs(keyData->DataSize, keyData->ObjRefs, [&dwHash](size_t offset, size_t count){
            dwHash = ((dwHash << 5) + dwHash) ^ (unsigned)offset;
            dwHash = ((dwHash << 5) + dwHash) ^ (unsigned)count;
            return true;
            });
    }

    return dwHash;
}

#endif
