import ReplayKit
import UIKit

@UIApplicationMain
final class AppDelegate: UIResponder, UIApplicationDelegate {
    var window: UIWindow?
    func application(_ a: UIApplication, didFinishLaunchingWithOptions o: [UIApplication.LaunchOptionsKey: Any]?) -> Bool {
        window = UIWindow(frame: UIScreen.main.bounds)
        window?.rootViewController = MainController()
        window?.makeKeyAndVisible()
        return true
    }
}

final class MainController: UIViewController {
    private let heading = UILabel(), code = UILabel(), note = UILabel(), who = UILabel()
    private let fresh = UIButton(type: .system), drop = UIButton(type: .system)
    private var clock: Timer?

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = UIColor(red: 0.945, green: 0.96, blue: 0.985, alpha: 1)
        view.semanticContentAttribute = .forceRightToLeft
        style(heading, 26, .bold, UIColor(red: 0.08, green: 0.13, blue: 0.24, alpha: 1))
        style(code, 46, .bold, UIColor(red: 0.04, green: 0.3, blue: 0.64, alpha: 1))
        style(note, 17, .regular, .darkGray)
        style(who, 17, .semibold, UIColor(red: 0.7, green: 0.13, blue: 0.13, alpha: 1))

        let picker = RPSystemBroadcastPickerView(frame: CGRect(x: 0, y: 0, width: 90, height: 90)) // Apple's own button; only the person can start sharing
        picker.preferredExtension = "laptophub.app.screen"
        picker.showsMicrophoneButton = false
        picker.widthAnchor.constraint(equalToConstant: 90).isActive = true
        picker.heightAnchor.constraint(equalToConstant: 90).isActive = true

        fresh.setTitle("קוד חדש", for: .normal)
        fresh.addTarget(self, action: #selector(newCode), for: .touchUpInside)
        drop.setTitle("נתק עכשיו ובטל גישה", for: .normal)
        drop.addTarget(self, action: #selector(forget), for: .touchUpInside)
        for b in [fresh, drop] { b.titleLabel?.font = .systemFont(ofSize: 19, weight: .semibold) }

        let stack = UIStackView(arrangedSubviews: [heading, code, note, picker, who, fresh, drop])
        stack.axis = .vertical
        stack.alignment = .center
        stack.spacing = 18
        stack.translatesAutoresizingMaskIntoConstraints = false
        let scroll = UIScrollView()
        scroll.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(scroll)
        scroll.addSubview(stack)
        let safe = view.safeAreaLayoutGuide, page = scroll.contentLayoutGuide
        NSLayoutConstraint.activate([
            scroll.topAnchor.constraint(equalTo: safe.topAnchor), scroll.bottomAnchor.constraint(equalTo: safe.bottomAnchor),
            scroll.leadingAnchor.constraint(equalTo: safe.leadingAnchor), scroll.trailingAnchor.constraint(equalTo: safe.trailingAnchor),
            stack.topAnchor.constraint(equalTo: page.topAnchor, constant: 32), stack.bottomAnchor.constraint(equalTo: page.bottomAnchor, constant: -24),
            stack.leadingAnchor.constraint(equalTo: page.leadingAnchor, constant: 24), stack.trailingAnchor.constraint(equalTo: page.trailingAnchor, constant: -24),
            stack.widthAnchor.constraint(equalTo: scroll.frameLayoutGuide.widthAnchor, constant: -48)
        ])
        refresh()
    }
    private func style(_ l: UILabel, _ size: CGFloat, _ w: UIFont.Weight, _ c: UIColor) {
        l.font = .systemFont(ofSize: size, weight: w)
        l.textColor = c
        l.textAlignment = .center
        l.numberOfLines = 0
    }

    override func viewWillAppear(_ animated: Bool) {
        super.viewWillAppear(animated)
        clock = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in self?.refresh() }
    }
    override func viewWillDisappear(_ animated: Bool) { clock?.invalidate(); super.viewWillDisappear(animated) }

    private func refresh() {
        let on = Store.sharing, c = Store.code, v = on ? Store.viewers : []
        heading.text = on ? "המכשיר מוכן לחיבור" : "מרכז הלפטופים"
        code.text = on ? c.prefix(4) + " " + c.suffix(4) : ""
        note.text = on
            ? "במחשב הראשי לוחצים על \"+ הוסף\", מקלידים את הכתובת ואת הקוד. הקוד מתחלף כל 10 דקות.\nכתובת: " + addresses().joined(separator: " , ") + "\n\nהמחשב רואה את המסך. Apple לא מאפשרת לשלוט בו מרחוק.\nכדי להפסיק, לוחצים שוב על הכפתור."
            : "כדי לראות את המסך במחשב, לוחצים על הכפתור העגול ואז על \"התחל שידור\"."
        who.text = v.isEmpty ? "" : "● צופה עכשיו: " + v.joined(separator: ", ")
        fresh.isHidden = !on
        drop.isHidden = Store.controllers.isEmpty
    }
    @objc private func newCode() { Store.newCode(); refresh() }
    @objc private func forget() {
        let a = UIAlertController(title: nil, message: "לנתק את כל המחשבים ולבטל להם את הגישה?", preferredStyle: .alert)
        a.addAction(UIAlertAction(title: "לא", style: .cancel))
        a.addAction(UIAlertAction(title: "כן", style: .destructive) { [weak self] _ in Store.controllers = [:]; Store.newCode(); self?.refresh() })
        present(a, animated: true)
    }
}
