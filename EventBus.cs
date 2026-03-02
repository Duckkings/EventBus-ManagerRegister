using System;
using System.Collections.Generic;
using UnityEngine;

/*
 * EventBus.cs
 *
 * 此脚本实现了一个灵活的事件派发系统，支持全局和本地作用域、基于标签的聚合、事件声明以及动态订阅与派发。
 * 它可与 UnityJsonDataEditor 的运行时数据系统配合使用。总线可配置为全局调度器（整个游戏共享）或者本地调度器（仅作用于场景某个子树）。
 *
 * 用法摘要：
 *
 * 1. 在使用总线之前，确保运行时数据表已经初始化。通常需要在游戏启动时调用 DataEntityRuntimeLoader.Initialize()。
 *    传入 Init() 的 IDataTableRuntime 实例必须能够通过 GetSchema() 返回表结构。详情请参见 UnityJsonDataEditor 项目的 README。
 *    EventBus 只有在 Init() 被调用时才会延迟加载这些表。
 *
 * 2. 将 EventBus 组件添加到某个 GameObject，并在 Inspector 或代码中配置以下字段后再调用 Init()：
 *      - mode: 选择 Global 或 Local。全局总线应通过服务定位器或其他集中访问方式暴露。
 *      - eventTableTemplateName: 事件定义表的模板名。每行至少需要有 `name` 列（事件名）和 `tags` 列（标签列表，使用 `|` 或 `,` 分隔）。
 *        调用 Init() 时，这些事件会被声明。
 *      - tagTableTemplateName: 标签定义表的模板名。每行至少需要有 `name` 列。标签名构成白名单，绑定未知标签会记录警告。
 *      - initTagFilters: 一个标签过滤字符串列表。每个字符串内使用 `|` 表示 AND，不同字符串之间视为 OR。
 *        例如 {"LevelEvent", "Global|Lifecycle"}，则声明所有包含 "LevelEvent" 的事件或同时包含 "Global" 和 "Lifecycle" 的事件。
 *        如果列表为空，则声明表中所有事件。
 *      - enableScopeCheckForLocal: 当为 true（默认）时，本地总线限制订阅者必须在该总线所挂载的 Transform 子树下；全局总线忽略此检查。
 *      - allowTriggerTagAtRuntime: 是否允许运行时调用 TriggerTagForTest()。该方法仅用于调试，通常应为 false。
 *      - logVerbose: 启用后将在初始化和派发期间输出额外日志，用于调试（可能产生大量输出）。
 *
 * 3. 请在启动代码中调用 Init(IDataTableRuntime dbRuntime)。此方法读取标签和事件表，应用过滤规则，并填充内部字典。
 *    不要依赖 Awake() 或 Start()；Init() 是显式调用，可在完成配置和数据库初始化之后的任何时间调用。
 *
 * 4. 使用 SubscribeEvent() 和 SubscribeTag() 注册回调。必须指定 owner（通常是 MonoBehaviour、GameObject 或 Transform）和回调委托。
 *    事件订阅仅接收事件的 payload；标签订阅接收包含事件名、标签、总线所有者、发送者、时间戳和 payload 的 Envelope。
 *    返回的 SubscriptionToken 可用于取消单个订阅；订阅者销毁时应调用 UnsubscribeAll(owner) 清理订阅。
 *
 * 5. 使用 PublishEvent() 按名称触发事件。可选提供 sender Transform 和 payload。
 *    若 payload 为 null，则总线会提供默认的单例 payload。事件首先派发给事件订阅者，然后派发给标签订阅者。
 *    未声明的事件名会生成警告，但仍然可以发布。
 *
 * 6. （可选）TriggerTagForTest() 仅用于测试，可直接向特定标签的所有订阅者发送 Envelope，
 *    绕过正常的事件语义，不应在正式逻辑中使用。
 *
 * 注：此脚本故意与 Unity 的 MonoBehaviour 生命周期方法解耦。
 *     请在合适的时机自行调用 Init()。
 */

public class EventBus : MonoBehaviour
{
    /// <summary>
    /// 确定总线类型：Global（无作用域限制）或 Local（限制订阅者必须是该 Transform 的子孙）。
    /// </summary>
    public enum BusMode
    {
        Global,
        Local
    }

    [Header("Configuration")]
    [Tooltip("选择此总线是全局还是本地。本地总线限制订阅者必须在其子层级中。")]
    public BusMode mode = BusMode.Global;

    [Tooltip("要加载的事件表模板名称，必须在运行时数据系统中定义。")]
    public string eventTableTemplateName;

    [Tooltip("要加载的标签表模板名称，必须在运行时数据系统中定义。")]
    public string tagTableTemplateName;

    [Tooltip("用于声明事件的过滤列表。每个元素使用 '|' 表示 AND，列表之间为 OR。")]
    public List<string> initTagFilters = new List<string>();

    [Tooltip("对于本地总线，限制订阅者必须位于此 Transform 的子树下。")]
    public bool enableScopeCheckForLocal = true;

    [Tooltip("是否允许运行时直接调用 TriggerTagForTest()。仅用于调试。")]
    public bool allowTriggerTagAtRuntime = false;

    [Tooltip("启用时在初始化和派发期间输出详细日志。")]
    public bool logVerbose = false;

    // ------------------------------------------------------------------------
    // Internal data structures
    // ------------------------------------------------------------------------

    /// <summary>
    /// Envelope 表示一次事件实例，聚合了发布的元数据供标签订阅者使用。
    /// </summary>
    public struct Envelope
    {
        public string eventName;
        public List<string> tags;
        public Transform busOwner;
        public Transform sender;
        public float time;
        public object payload;
    }

    /// <summary>
    /// 事件定义保存已声明的标签以及事件是否源自表格。
    /// 即使不在表中声明，也可以通过 RegisterCustomEvent() 在运行时注册事件。
    /// </summary>
    private struct EventDef
    {
        public string eventName;
        public HashSet<string> tags;
        public bool isDeclaredFromTable;
    }

    /// <summary>
    /// 用于取消订阅的令牌，每个订阅对应一个唯一令牌。
    /// </summary>
    public struct SubscriptionToken
    {
        internal int id;

        public bool IsValid => id != 0;
    }

    /// <summary>
    /// 表示一个单独的订阅。存储回调、订阅者对象以及是否为标签订阅。
    /// 可以通过 Unsubscribe() 使订阅失效。
    /// </summary>
    private class Subscription
    {
        public SubscriptionToken token;
        public UnityEngine.Object owner;
        public string key;            // eventName 或 tagName
        public bool isTagSubscription;
        public Delegate callback;     // 事件订阅使用 Action<object>，标签订阅使用 Action<Envelope>
        public bool isActive;
    }

    /// <summary>
    /// 当发布的 payload 为 null 时使用的占位 payload 对象，避免重复分配。
    /// </summary>
    private static readonly object NoDataPayload = new object[] { "nodata" };

    // 订阅查找：eventName -> 订阅者列表
    private readonly Dictionary<string, List<Subscription>> _eventSubs = new Dictionary<string, List<Subscription>>();

    // 订阅查找：tagName -> 订阅者列表（接收 Envelope）
    private readonly Dictionary<string, List<Subscription>> _tagSubs = new Dictionary<string, List<Subscription>>();

    // 事件定义：eventName -> EventDef
    private readonly Dictionary<string, EventDef> _eventDefs = new Dictionary<string, EventDef>();

    // 从表格加载的有效标签
    private readonly HashSet<string> _validTags = new HashSet<string>();

    // 订阅者对象 -> 令牌列表，用于对象销毁时批量取消订阅
    private readonly Dictionary<UnityEngine.Object, List<SubscriptionToken>> _ownerTokens = new Dictionary<UnityEngine.Object, List<SubscriptionToken>>();

    // 令牌 -> 订阅对象，使取消订阅能在常量时间内完成。
    private readonly Dictionary<int, Subscription> _tokenToSub = new Dictionary<int, Subscription>();

    // 令牌 ID 生成器
    private int _nextTokenId = 1;

    // 缓存的总线自身 Transform 引用，在 Init() 中赋值
    private Transform _busOwnerTransform;

    // 传入 Init() 的数据库运行时接口。关于实现此接口的详细信息参见 UnityJsonDataEditor 的 README。
    private IDataTableRuntime _dbRuntime;

    // ------------------------------------------------------------------------
    // Initialization API
    // ------------------------------------------------------------------------

    /// <summary>
    /// 调用此方法初始化 EventBus。
    /// 必须在配置字段设置完毕并且运行时数据表初始化之后显式调用。
    /// Init() 会读取标签和事件表，应用过滤规则，并填充内部查找结构。
    /// 再次调用此方法将不起作用。
    /// </summary>
    /// <param name="dbRuntime">提供 GetSchema() 的运行时表加载器，应为通过 DataEntityRuntimeLoader.Initialize() 初始化的对象。</param>
    public void Init(IDataTableRuntime dbRuntime)
    {
        if (_dbRuntime != null)
        {
            // 已经初始化
            return;
        }

        _dbRuntime = dbRuntime ?? throw new ArgumentNullException(nameof(dbRuntime));
        _busOwnerTransform = this.transform;

        if (logVerbose)
        {
            Debug.Log($"[EventBus] Initialising bus '{name}' (mode={mode}).");
        }

        // 先加载标签
        if (!string.IsNullOrEmpty(tagTableTemplateName))
        {
            LoadTagsFromTable(tagTableTemplateName);
        }
        else if (logVerbose)
        {
            Debug.LogWarning($"[EventBus] Tag table template name is empty on bus '{name}'.  Tag validation will be skipped.");
        }

        // 根据过滤规则加载并声明事件
        if (!string.IsNullOrEmpty(eventTableTemplateName))
        {
            int declared = LoadAndDeclareEventsFromTable(eventTableTemplateName, initTagFilters);
            if (declared == 0)
            {
                Debug.LogWarning($"[EventBus] No events declared after applying filters on bus '{name}'. Filters: {string.Join(", ", initTagFilters)}");
            }
        }
        else
        {
            Debug.LogWarning($"[EventBus] Event table template name is empty on bus '{name}'.  No events will be declared by default.");
        }
    }

    // ------------------------------------------------------------------------
    // Table loading
    // ------------------------------------------------------------------------

    /// <summary>
    /// 读取标签表并填充有效标签集合。重复的条目会被记录并忽略，没有名称的标签会被跳过。
    /// </summary>
    private void LoadTagsFromTable(string tagTemplate)
    {
        if (logVerbose)
        {
            Debug.Log($"[EventBus] Loading tags from template '{tagTemplate}' for bus '{name}'.");
        }

        TableSchema schema;
        try
        {
            schema = _dbRuntime.GetSchema(tagTemplate);
        }
        catch (Exception ex)
        {
            Debug.LogError($"[EventBus] Failed to load tag schema '{tagTemplate}': {ex.Message}");
            return;
        }

        if (schema == null || schema.instances == null)
        {
            Debug.LogWarning($"[EventBus] Tag schema '{tagTemplate}' has no instances.  No tags loaded.");
            return;
        }

        HashSet<string> seen = new HashSet<string>();
        foreach (var kvp in schema.instances)
        {
            var inst = kvp.Value;
            if (inst == null) continue;
            string tagName = inst.GetString("name", string.Empty);
            if (string.IsNullOrEmpty(tagName)) continue;

            if (!seen.Add(tagName))
            {
                Debug.LogWarning($"[EventBus] Duplicate tag '{tagName}' in tag table '{tagTemplate}'.  Skipping duplicate.");
                continue;
            }
            _validTags.Add(tagName);
        }
        if (logVerbose)
        {
            Debug.Log($"[EventBus] Loaded {_validTags.Count} valid tags for bus '{name}'.");
        }
    }

    /// <summary>
    /// 读取事件表，根据提供的标签列表过滤事件，并在总线中声明匹配的事件。
    /// 重复的事件名称会被记录并忽略，名称为空的事件会被跳过。
    /// 事件包含无效标签会输出警告，并从该事件的标签集合中移除这些标签。
    /// </summary>
    /// <returns>声明的事件数量。</returns>
    private int LoadAndDeclareEventsFromTable(string eventTemplate, List<string> filters)
    {
        if (logVerbose)
        {
            Debug.Log($"[EventBus] Loading events from template '{eventTemplate}' for bus '{name}'.");
        }

        TableSchema schema;
        try
        {
            schema = _dbRuntime.GetSchema(eventTemplate);
        }
        catch (Exception ex)
        {
            Debug.LogError($"[EventBus] Failed to load event schema '{eventTemplate}': {ex.Message}");
            return 0;
        }

        if (schema == null || schema.instances == null)
        {
            Debug.LogWarning($"[EventBus] Event schema '{eventTemplate}' has no instances.  No events declared.");
            return 0;
        }

        int declaredCount = 0;
        HashSet<string> seenEventNames = new HashSet<string>();
        foreach (var kvp in schema.instances)
        {
            var inst = kvp.Value;
            if (inst == null) continue;

            string eventName = inst.GetString("name", string.Empty);
            if (string.IsNullOrEmpty(eventName)) continue;

            if (!seenEventNames.Add(eventName))
            {
                Debug.LogWarning($"[EventBus] Duplicate event name '{eventName}' in event table '{eventTemplate}'.  Skipping duplicate.");
                continue;
            }

            // 从 'tags' 列解析标签列表。如果你的表使用不同的列名（例如 'Tage'），请在此修改。
            string tagStr = inst.GetString("tags", string.Empty);
            HashSet<string> tags = ParseTags(tagStr);

            // 根据白名单验证标签
            HashSet<string> validTagSet = new HashSet<string>();
            foreach (var t in tags)
            {
                if (_validTags.Count > 0 && !_validTags.Contains(t))
                {
                    Debug.LogWarning($"[EventBus] Event '{eventName}' references undefined tag '{t}'.  Tag will be ignored.");
                    continue;
                }
                validTagSet.Add(t);
            }

            // 应用过滤规则：如果没有提供过滤器，则接受所有事件
            if (filters != null && filters.Count > 0)
            {
                if (!IsEventMatchedFilters(validTagSet, filters))
                {
                    // 不匹配任何过滤器，跳过声明
                    if (logVerbose)
                    {
                        Debug.Log($"[EventBus] Skipping event '{eventName}' due to filters on bus '{name}'.");
                    }
                    continue;
                }
            }

            // 在总线中声明该事件
            DeclareEvent(eventName, validTagSet, true);
            declaredCount++;
        }

        if (logVerbose)
        {
            Debug.Log($"[EventBus] Declared {declaredCount} events for bus '{name}'.");
        }
        return declaredCount;
    }

    /// <summary>
    /// 判断候选事件（由其标签集合标识）是否匹配至少一个 OR 分隔的过滤字符串。
    /// 每个过滤字符串使用 '|' 表示 AND。
    /// 当过滤列表为空时，所有事件都匹配。
    /// </summary>
    private bool IsEventMatchedFilters(HashSet<string> eventTags, List<string> filters)
    {
        foreach (var filterStr in filters)
        {
            if (string.IsNullOrEmpty(filterStr)) continue;
            bool allPresent = true;
            string[] requiredTags = filterStr.Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var req in requiredTags)
            {
                if (!eventTags.Contains(req))
                {
                    allPresent = false;
                    break;
                }
            }
            if (allPresent) return true;
        }
        return false;
    }

    /// <summary>
    /// 为给定事件名和标签集合添加声明。
    /// 如果该事件已经被声明，则记录警告并不做任何操作。
    /// </summary>
    private void DeclareEvent(string eventName, HashSet<string> tags, bool fromTable)
    {
        if (_eventDefs.ContainsKey(eventName))
        {
            Debug.LogWarning($"[EventBus] Attempt to redeclare event '{eventName}' on bus '{name}'.  Original declaration is retained.");
            return;
        }
        EventDef def;
        def.eventName = eventName;
        def.tags = tags;
        def.isDeclaredFromTable = fromTable;
        _eventDefs[eventName] = def;
    }

    // ------------------------------------------------------------------------
    // Runtime registration API
    // ------------------------------------------------------------------------

    /// <summary>
    /// 在运行时注册自定义事件。标签应以分隔字符串传入，格式与表格相同。
    /// 未知标签会输出警告并被忽略。如果事件已经被声明，则此调用会被忽略并记录警告。
    /// </summary>
    public void RegisterCustomEvent(string eventName, string tagStr)
    {
        if (string.IsNullOrEmpty(eventName)) return;
        HashSet<string> tags = ParseTags(tagStr);
        HashSet<string> validTagSet = new HashSet<string>();
        foreach (var t in tags)
        {
            if (_validTags.Count > 0 && !_validTags.Contains(t))
            {
                Debug.LogWarning($"[EventBus] Custom event '{eventName}' references undefined tag '{t}'.  Tag will be ignored.");
            }
            else
            {
                validTagSet.Add(t);
            }
        }
        DeclareEvent(eventName, validTagSet, false);
    }

    // ------------------------------------------------------------------------
    // Subscription API
    // ------------------------------------------------------------------------

    /// <summary>
    /// 按名称订阅特定事件。owner 必须是 UnityEngine.Object（如 MonoBehaviour、GameObject 或 Transform），用于标识订阅者以便后续取消。
    /// 回调接收事件的 payload 对象。返回的令牌可用于调用 Unsubscribe() 取消单个订阅。
    /// 如果由于作用域限制而拒绝订阅，则返回一个无效令牌（id = 0）。
    /// </summary>
    public SubscriptionToken SubscribeEvent(UnityEngine.Object owner, string eventName, Action<object> onEvent)
    {
        if (owner == null || string.IsNullOrEmpty(eventName) || onEvent == null)
        {
            Debug.LogWarning($"[EventBus] SubscribeEvent called with invalid arguments on bus '{name}'.");
            return new SubscriptionToken();
        }

        // 对于本地总线进行作用域检查
        if (mode == BusMode.Local && enableScopeCheckForLocal)
        {
            if (!IsOwnerInSubtree(owner, _busOwnerTransform))
            {
                Debug.LogWarning($"[EventBus] Subscription rejected on bus '{name}': owner '{owner}' is not in the local scope of this bus.");
                return new SubscriptionToken();
            }
        }

        int tokenId = _nextTokenId++;
        Subscription sub = new Subscription
        {
            token = new SubscriptionToken { id = tokenId },
            owner = owner,
            key = eventName,
            isTagSubscription = false,
            callback = onEvent,
            isActive = true
        };
        if (!_eventSubs.TryGetValue(eventName, out var list))
        {
            list = new List<Subscription>();
            _eventSubs[eventName] = list;
        }
        list.Add(sub);
        _tokenToSub[tokenId] = sub;
        if (!_ownerTokens.TryGetValue(owner, out var ownerList))
        {
            ownerList = new List<SubscriptionToken>();
            _ownerTokens[owner] = ownerList;
        }
        ownerList.Add(sub.token);
        return sub.token;
    }

    /// <summary>
    /// 订阅一个标签。owner 必须是 UnityEngine.Object，用于标识订阅者。
    /// 回调接收包含事件元数据的 Envelope。
    /// 如果标签未在标签表中定义，则订阅将被拒绝。
    /// 返回的令牌可用于调用 Unsubscribe()。
    /// </summary>
    public SubscriptionToken SubscribeTag(UnityEngine.Object owner, string tagName, Action<Envelope> onEnvelope)
    {
        if (owner == null || string.IsNullOrEmpty(tagName) || onEnvelope == null)
        {
            Debug.LogWarning($"[EventBus] SubscribeTag called with invalid arguments on bus '{name}'.");
            return new SubscriptionToken();
        }

        // 检查白名单
        if (_validTags.Count > 0 && !_validTags.Contains(tagName))
        {
            Debug.LogWarning($"[EventBus] SubscribeTag rejected on bus '{name}': tag '{tagName}' is not defined.");
            return new SubscriptionToken();
        }

        // 对于本地总线进行作用域检查
        if (mode == BusMode.Local && enableScopeCheckForLocal)
        {
            if (!IsOwnerInSubtree(owner, _busOwnerTransform))
            {
                Debug.LogWarning($"[EventBus] Tag subscription rejected on bus '{name}': owner '{owner}' is not in local scope.");
                return new SubscriptionToken();
            }
        }

        int tokenId = _nextTokenId++;
        Subscription sub = new Subscription
        {
            token = new SubscriptionToken { id = tokenId },
            owner = owner,
            key = tagName,
            isTagSubscription = true,
            callback = onEnvelope,
            isActive = true
        };
        if (!_tagSubs.TryGetValue(tagName, out var list))
        {
            list = new List<Subscription>();
            _tagSubs[tagName] = list;
        }
        list.Add(sub);
        _tokenToSub[tokenId] = sub;
        if (!_ownerTokens.TryGetValue(owner, out var ownerList))
        {
            ownerList = new List<SubscriptionToken>();
            _ownerTokens[owner] = ownerList;
        }
        ownerList.Add(sub.token);
        return sub.token;
    }

    // ------------------------------------------------------------------------
    // Publish API
    // ------------------------------------------------------------------------

    /// <summary>
    /// 按名称发布事件。sender 可以为 null，payload 也可以为 null，此时使用共享的占位对象。
    /// 事件首先派发给事件订阅者（Action&lt;object&gt;），然后构造 Envelope 并派发给标签订阅者（Action&lt;Envelope&gt;）。
    /// 未知事件会生成警告，但如果标签之前已声明或注册，仍然会派发给标签订阅者。
    /// </summary>
    public void PublishEvent(Transform sender, string eventName, object payload)
    {
        if (string.IsNullOrEmpty(eventName)) return;
        object actualPayload = payload ?? NoDataPayload;

        // 确保存在事件定义（用于标签），若未知则输出警告
        List<string> eventTagsList;
        if (_eventDefs.TryGetValue(eventName, out var def))
        {
            eventTagsList = new List<string>(def.tags);
        }
        else
        {
            Debug.LogWarning($"[EventBus] Publishing unknown event '{eventName}' on bus '{name}'.  No tags will be dispatched unless event was declared previously.");
            eventTagsList = new List<string>();
        }

        // 派发给事件订阅者
        if (_eventSubs.TryGetValue(eventName, out var subs))
        {
            // 复制订阅列表进行迭代，以防回调修改订阅集合
            var array = subs.ToArray();
            foreach (var sub in array)
            {
                if (!sub.isActive) continue;
                if (sub.callback is Action<object> a)
                {
                    try
                    {
                        a(actualPayload);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"[EventBus] Exception in event subscriber for '{eventName}' on bus '{name}': {ex}");
                    }
                }
            }
        }

        // 为标签订阅者构造一次 Envelope
        Envelope env;
        env.eventName = eventName;
        env.tags = eventTagsList;
        env.busOwner = _busOwnerTransform;
        env.sender = sender;
        env.time = Time.time;
        env.payload = actualPayload;

        // 对每个标签派发给标签订阅者
        foreach (var t in eventTagsList)
        {
            if (_tagSubs.TryGetValue(t, out var tagList))
            {
                var tagArray = tagList.ToArray();
                foreach (var sub in tagArray)\n+                {
                    if (!sub.isActive) continue;
                    if (sub.callback is Action<Envelope> a)
                    {
                        try
                        {
                            a(env);
                        }
                        catch (Exception ex)
                        {
                            Debug.LogError($"[EventBus] Exception in tag subscriber for '{t}' on bus '{name}': {ex}");
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// 用于测试的钩子，可在没有实际事件的情况下触发标签。
    /// 仅当 allowTriggerTagAtRuntime 为 true 时可用。
    /// 此方法会构造一个带有虚拟事件名的合成 Envelope。
    /// 仅供调试工具使用，不应在游戏逻辑中使用。
    /// </summary>
    public void TriggerTagForTest(Transform sender, string tagName, string reasonEventName = "__DebugTagTrigger__", object payload = null)
    {
        if (!allowTriggerTagAtRuntime)
        {
            Debug.LogWarning($"[EventBus] TriggerTagForTest is disabled on bus '{name}'.");
            return;
        }
        if (string.IsNullOrEmpty(tagName)) return;
        if (_validTags.Count > 0 && !_validTags.Contains(tagName))
        {
            Debug.LogWarning($"[EventBus] TriggerTagForTest rejected on bus '{name}': tag '{tagName}' is not defined.");
            return;
        }
        Envelope env;
        env.eventName = reasonEventName;
        env.tags = new List<string> { tagName };
        env.busOwner = _busOwnerTransform;
        env.sender = sender;
        env.time = Time.time;
        env.payload = payload ?? NoDataPayload;
        if (_tagSubs.TryGetValue(tagName, out var tagList))
        {
            var tagArray = tagList.ToArray();
            foreach (var sub in tagArray)
            {
                if (!sub.isActive) continue;
                if (sub.callback is Action<Envelope> a)
                {
                    try
                    {
                        a(env);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"[EventBus] Exception in TriggerTagForTest subscriber for '{tagName}' on bus '{name}': {ex}");
                    }
                }
            }
        }
    }

    // ------------------------------------------------------------------------
    // Unsubscribe API
    // ------------------------------------------------------------------------

    /// <summary>
    /// 取消由其令牌标识的单个订阅。如果令牌无效或已被移除，则此调用不会产生效果。
    /// </summary>
    public void Unsubscribe(SubscriptionToken token)
    {
        if (!token.IsValid) return;
        if (!_tokenToSub.TryGetValue(token.id, out var sub)) return;
        // 将订阅标记为无效并从列表中移除
        sub.isActive = false;
        _tokenToSub.Remove(token.id);
        // 从事件列表或标签列表中移除
        if (sub.isTagSubscription)
        {
            if (_tagSubs.TryGetValue(sub.key, out var list))
            {
                list.Remove(sub);
            }
        }
        else
        {
            if (_eventSubs.TryGetValue(sub.key, out var list))
            {
                list.Remove(sub);
            }
        }
        // 注意：此处我们故意不从 ownerTokens 移除令牌，
        // 以保持取消订阅操作为 O(1)。剩余的令牌将在调用 UnsubscribeAll(owner) 时被跳过。
    }

    /// <summary>
    /// 取消与特定 owner 关联的所有订阅。
    /// 通常在 owner 的 OnDestroy 或 OnDisable 中调用，以避免出现悬挂订阅。
    /// 此操作的复杂度与该对象拥有的订阅数量成正比。
    /// </summary>
    public void UnsubscribeAll(UnityEngine.Object owner)
    {
        if (owner == null) return;
        if (!_ownerTokens.TryGetValue(owner, out var tokens)) return;
        foreach (var token in tokens)
        {
            if (token.IsValid) Unsubscribe(token);
        }
        _ownerTokens.Remove(owner);
    }

    // ------------------------------------------------------------------------
    // Debug / Utility API
    // ------------------------------------------------------------------------

    /// <summary>
    /// 打印指定事件的订阅者列表，用于调试或检查工具。
    /// </summary>
    public void DumpSubscribersOfEvent(string eventName)
    {
        Debug.Log($"[EventBus] Subscribers of event '{eventName}' on bus '{name}':");
        if (_eventSubs.TryGetValue(eventName, out var list))
        {
            foreach (var sub in list)
            {
                Debug.Log($" - owner={sub.owner}, active={sub.isActive}");
            }
        }
        else
        {
            Debug.Log(" (none)");
        }
    }

    /// <summary>
    /// 打印指定标签的订阅者列表，用于调试或检查工具。
    /// </summary>
    public void DumpSubscribersOfTag(string tagName)
    {
        Debug.Log($"[EventBus] Subscribers of tag '{tagName}' on bus '{name}':");
        if (_tagSubs.TryGetValue(tagName, out var list))
        {
            foreach (var sub in list)
            {
                Debug.Log($" - owner={sub.owner}, active={sub.isActive}");
            }
        }
        else
        {
            Debug.Log(" (none)");
        }
    }

    // ------------------------------------------------------------------------
    // Helper methods
    // ------------------------------------------------------------------------

    /// <summary>
    /// 将标签字符串拆分为一个标签集合。接受 '|' 或 ',' 作为分隔符，
    /// 会修剪空白并移除空条目。
    /// </summary>
    private static HashSet<string> ParseTags(string tagStr)
    {
        var result = new HashSet<string>();
        if (string.IsNullOrEmpty(tagStr)) return result;
        var parts = tagStr.Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var p in parts)
        {
            var trimmed = p.Trim();
            if (!string.IsNullOrEmpty(trimmed)) result.Add(trimmed);
        }
        return result;
    }

    /// <summary>
    /// 判断给定的 owner 是否在指定的根 transform 的子树中。
    /// 支持 MonoBehaviour、GameObject 和 Transform 类型的 owner。
    /// 其他类型返回 false。
    /// </summary>
    private static bool IsOwnerInSubtree(UnityEngine.Object owner, Transform root)
    {
        if (root == null) return false;
        Transform targetTransform = null;
        switch (owner)
        {
            case Transform t:
                targetTransform = t;
                break;
            case GameObject go:
                targetTransform = go.transform;
                break;
            case MonoBehaviour mb:
                targetTransform = mb.transform;
                break;
        }
        if (targetTransform == null) return false;
        // 使用 Transform.IsChildOf 执行层级检查。
        // 如果 targetTransform 是 root 的子孙（或就是 root）则返回 true。
        return targetTransform.IsChildOf(root);
    }
}

// ------------------------------------------------------------------------
// Supporting interfaces and data structures for runtime data loading
// ------------------------------------------------------------------------

/// <summary>
/// 表示运行时数据表加载器。EventBus 不实现此接口，而是期望由你的数据系统（例如 UnityJsonDataEditor）提供具体实现。
/// 在调用 EventBus.Init() 之前必须先初始化此加载器。
/// </summary>
public interface IDataTableRuntime
{
    /// <summary>
    /// 获取指定模板的表结构，如果模板不存在则返回 null。
    /// 应当在其他地方调用 DataEntityRuntimeLoader.Initialize() 来填充表结构，然后再调用 EventBus.Init()。
    /// </summary>
    /// <param name="templateName">要加载的模板名称。</param>
    TableSchema GetSchema(string templateName);
}

/// <summary>
/// 表示数据表的结构，实例以实例名称为键。详细信息请参阅 UnityJsonDataEditor 文档。
/// </summary>
public class TableSchema
{
    public Dictionary<string, TableInstance> instances;
}

/// <summary>
/// 表示表中的一行，提供类型化的列访问器。
/// EventBus 仅使用 GetString()，如有需要可扩展其他访问器。
/// </summary>
public class TableInstance
{
    private readonly Dictionary<string, object> _fields;

    public TableInstance(Dictionary<string, object> fields)
    {
        _fields = fields;
    }

    /// <summary>
    /// 返回指定列名的字符串值。
    /// 如果该列不存在或不是字符串，则返回提供的默认值。
    /// </summary>
    public string GetString(string columnName, string defaultValue)
    {
        if (_fields != null && _fields.TryGetValue(columnName, out var val))
        {
            if (val is string s) return s;
        }
        return defaultValue;
    }
}