package com.localbridge.app.connection

internal fun verifyListenerRefresh(step: (String) -> Unit = {}) {
    val tasks = ArrayDeque<Runnable>()
    val timers = mutableSetOf<Runnable>()
    val changes = mutableListOf<Boolean>()
    val refresh = VerificationListenerRefresh<Any, Any>(tasks::addLast,
        { timers.add(it) }, { timers.remove(it) }) { changes.add(it) }
    val owner = Any()
    val bridge = Any()
    var allowed: Boolean? = true
    var unbinds = 0
    var rebinds = 0
    var finishes = 0

    fun approved(binding: VerificationListenerRefresh.Binding<Any>? = null, unbindSucceeds: Boolean = true,
        rebindSucceeds: Boolean = true): Boolean =
        refresh.refresh(owner, bridge, binding, { allowed == true }, {
            unbinds++
            unbindSucceeds
        }, {
            rebinds++
            rebindSucceeds
        }, { finishes++ })

    step("wait for ready lease")
    val old = refresh.connected(Any())
    refresh.ready(old, bridge)
    check(approved(old) && !approved(old))
    check(refresh.isRefreshing(owner) && refresh.current == null && timers.size == 1)
    check(unbinds == 1 && rebinds == 0 && changes == listOf(true, false))
    tasks.removeFirst().run()
    check(refresh.isRefreshing(owner) && rebinds == 1 && finishes == 0)
    val new = refresh.connected(Any())
    check(refresh.isRefreshing(owner) && changes == listOf(true, false))
    refresh.ready(old, bridge)
    refresh.disconnected(old)
    check(refresh.isRefreshing(owner) && refresh.current === new)
    refresh.ready(new, bridge)
    check(!refresh.refreshPending && finishes == 1 && timers.isEmpty())
    check(changes == listOf(true, false, true) && !approved(old))

    step("unbind failure preserves live binding")
    check(approved(new, unbindSucceeds = false))
    check(refresh.current === new && !refresh.refreshPending && timers.isEmpty() && tasks.isEmpty() && unbinds == 2)

    step("denied or unavailable authority")
    refresh.disconnected(new)
    for (denied in listOf(false, null)) {
        allowed = denied
        check(!approved() && unbinds == 2 && rebinds == 1 && tasks.isEmpty())
    }

    for (denied in listOf(false, null)) {
        allowed = true
        check(approved())
        allowed = denied
        tasks.removeFirst().run()
        check(!refresh.refreshPending && timers.isEmpty() && rebinds == 1)
    }

    step("new Android callback suppresses duplicate request")
    allowed = true
    check(approved())
    val replacement = refresh.connected(Any())
    tasks.removeFirst().run()
    check(refresh.isRefreshing(owner) && rebinds == 1)
    refresh.ready(replacement, bridge)
    check(!refresh.refreshPending && refresh.current === replacement && rebinds == 1)

    step("disconnected recovery times out without retry")
    refresh.disconnected(replacement)
    check(approved())
    tasks.removeFirst().run()
    val lateTimer = timers.single()
    check(rebinds == 2 && refresh.isRefreshing(owner) && !approved())
    lateTimer.run()
    check(!refresh.refreshPending && rebinds == 2 && timers.isEmpty())
    val late = refresh.connected(Any())
    refresh.ready(late, bridge)
    check(!refresh.refreshPending && rebinds == 2 && !approved())

    step("cancel and late timer leave later attempt intact")
    refresh.disconnected(late)
    check(approved())
    refresh.cancel(owner)
    check(approved())
    lateTimer.run()
    tasks.removeFirst().run()
    check(refresh.isRefreshing(owner) && rebinds == 2)
    allowed = false
    check(!refresh.isRefreshing(owner))
    tasks.removeFirst().run()
    check(rebinds == 2 && timers.isEmpty())

    step("rejected rebind exits refresh")
    allowed = true
    check(approved(rebindSucceeds = false))
    tasks.removeFirst().run()
    check(!refresh.refreshPending && rebinds == 3 && timers.isEmpty())
}

internal fun verifySyntheticNotificationCandidates(step: (String) -> Unit = {}) {
    // Values are generated in memory. Assertions and instrumentation output contain no message content.
    val first = (100_000..899_999).random().toString()
    val second = (900_000..999_999).random().toString()
    val prefix = first.take(4)
    val suffix = first.takeLast(2)
    val parser = VerificationCodeText
    for ((case, value) in listOf(
        "ideographic space and reminder" to "验证码：\u3000$first\u00a0（五分钟内有效）。请勿分享验证码。",
        "nonbreaking space and connector" to "校验码\u00a0为\u00a0$first",
        "reverse Chinese with ideographic space" to "$first\u3000是您的校验码",
        "separate validity duration" to "验证码 $first 5分钟内有效",
        "repeat same candidate" to "验证码 $first，校验码 $first",
        "reverse English" to "$first is your Example verification code.",
        "English nonbreaking space" to "Verification code:\u00a0$first",
    )) {
        step(case)
        check(parser.extract(value) == first)
    }
    step("long blank separator")
    check(parser.extract("验证码" + " ".repeat(4_000)) == null)

    for ((case, fragment) in listOf(
        "trailing mask" to "验证码 $prefix**",
        "leading mask" to "＊＊＊＊$prefix 是验证码",
        "space split" to "验证码 $prefix $suffix",
        "hyphen split" to "验证码 $prefix-$suffix",
        "ideographic split" to "验证码 $prefix\u3000$suffix",
        "nonbreaking split" to "验证码 $prefix\u00a0$suffix",
    )) {
        step(case)
        check(parser.extract(fragment) == null)
        check(parser.diagnoseFailure(fragment) == CodeProbeStatus.NoVisibleDigits)
    }

    for ((case, text, status) in listOf(
        Triple("full mask", "验证码：••••••", CodeProbeStatus.NoVisibleDigits),
        Triple("placeholder", "验证码已隐藏", CodeProbeStatus.NoVisibleDigits),
        Triple("unrelated digits", "订单编号 $first", CodeProbeStatus.Unrecognized),
        Triple("multiple candidates", "验证码 $first，动态码 $second", CodeProbeStatus.Ambiguous),
    )) {
        step(case)
        check(parser.extract(text) == null)
        check(parser.diagnoseFailure(text) == status)
    }
}
